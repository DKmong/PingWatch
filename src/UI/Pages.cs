using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace PingWatch
{
    abstract class Page : Canvas
    {
        public string Title = "";
        string subtitle = "";

        protected Rectangle Body
        {
            get
            {
                int x = S(28), y = S(96);
                return new Rectangle(x, y, Math.Max(0, Width - x * 2), Math.Max(0, Height - y - S(24)));
            }
        }

        protected void SetSubtitle(string s)
        {
            if (s == subtitle) return;
            subtitle = s;
            Invalidate(new Rectangle(0, S(56), Width, S(34)));
        }

        protected override void Render(Graphics g)
        {
            Theme.Draw(g, Title, Theme.Bold(17f), Theme.Text, new Rectangle(S(28), S(22), Width - S(56), S(38)), Theme.L);
            Theme.Draw(g, subtitle, Theme.Ui(9f), Theme.Sub, new Rectangle(S(28), S(60), Width - S(56), S(24)), Theme.L);
            RenderBody(g);
        }

        protected virtual void RenderBody(Graphics g) { }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            LayoutBody(Body);
        }

        protected abstract void LayoutBody(Rectangle b);
        public abstract void UpdateView(TrayApp app, EngineSnapshot s, bool force);
    }

    sealed class DashboardPage : Page
    {
        readonly VerdictCard verdict = new VerdictCard();
        readonly TileRow tiles = new TileRow();
        readonly LatencyChart chart = new LatencyChart();
        readonly StatStrip stats = new StatStrip();
        // 매초 같은 값을 다시 넣고 다시 그리지 않도록, 마지막으로 보여 준 입력을 기억한다.
        List<string[]> shownPath;
        int shownPathCount = -1;
        string shownStage, pathText = "";
        bool verdictDirty;

        public DashboardPage()
        {
            Title = "대시보드";
            Controls.Add(verdict);
            Controls.Add(tiles);
            Controls.Add(chart);
            Controls.Add(stats);
        }

        protected override void LayoutBody(Rectangle b)
        {
            int gap = S(14), y = b.Y;
            verdict.SetBounds(b.X, y, b.Width, S(100));
            y += S(100) + gap;
            tiles.SetBounds(b.X, y, b.Width, S(126));
            y += S(126) + gap;
            int statsH = S(72);
            stats.SetBounds(b.X, b.Bottom - statsH, b.Width, statsH);
            chart.SetBounds(b.X, y, b.Width, Math.Max(S(140), b.Bottom - statsH - gap - y));
        }

        public override void UpdateView(TrayApp app, EngineSnapshot s, bool force)
        {
            if (force || !ReferenceEquals(s.PathNodes, shownPath) || s.PathNodes.Count != shownPathCount || s.Stage != shownStage)
            {
                shownPath = s.PathNodes;
                shownPathCount = s.PathNodes.Count;
                shownStage = s.Stage;
                pathText = s.PathNodes.Count > 1
                    ? string.Join("   →   ", s.PathNodes.Skip(1).Select(n => n[0] + " " + n[1]))
                    : s.Stage + "…";
            }
            SetSubtitle(pathText);

            TimeSpan up = DateTime.Now - s.StartTime;
            string duration = Fmt.Duration(up);
            string stat = s.EventCount + "회";
            string statSub = "튐 횟수 · 감시 " + duration;
            verdictDirty = force;
            if (verdict.Stat != stat || verdict.StatSub != statSub)
            {
                verdict.Stat = stat;
                verdict.StatSub = statSub;
                verdictDirty = true;
            }
            if (s.Stage.StartsWith("오류", StringComparison.Ordinal))
                SetVerdict("\uE783", Theme.Bad, "감시를 시작하지 못했어요", s.Stage + ". 설정 화면에서 외부 기준 서버를 확인하세요.");
            else if (s.Stage == MonitorEngine.StageNoNet)
                SetVerdict("\uE783", Theme.Bad, "인터넷 연결을 찾지 못했어요", "랜선이나 와이파이 연결을 확인하세요. 연결되면 자동으로 시작해요.");
            else if (s.Stage == MonitorEngine.StageNoReply && !s.Paused)
                SetVerdict("\uE783", Theme.Bad, "외부 기준 서버가 핑에 응답하지 않아요",
                    "인터넷 연결을 확인하고, 설정의 외부 기준 서버에 8.8.8.8처럼 핑에 응답하는 서버를 넣으세요. 응답이 오면 자동으로 시작해요.");
            else if (s.Paused)
                SetVerdict("\uE769", Theme.Muted, "감시를 멈춰 뒀어요", "트레이 아이콘을 오른쪽 클릭해서 '감시 다시 시작'을 누르면 이어서 기록해요.");
            else if (s.Stage == MonitorEngine.StageChecking || s.Stage == MonitorEngine.StagePath)
                SetVerdict("\uE895", Theme.Accent, "준비 중이에요", s.Stage + "이에요. 랜카드 설정과 측정 경로를 확인하고 있어요.");
            else if (s.Stage == MonitorEngine.StageWarmup)
                SetVerdict("\uE916", Theme.Accent, "평소 핑을 재는 중이에요", "처음 10번 측정으로 기준값을 잡아요. 게임을 켜고 그대로 두세요.");
            else if (s.SpikingNow)
                SetVerdict("\uE7BA", Theme.Bad, "지금 핑이 튀고 있어요", "알림 없이 조용히 기록하는 중이에요. 끝나면 튐 기록에 원인이 정리돼요.");
            else if (s.EventCount == 0)
                SetVerdict("\uE73E", Theme.Ok, "안정적이에요", "아직 튐이 없어요. 게임하는 동안 켜두면 알림 없이 조용히 기록해요.");
            else
            {
                Category top = s.Tops[0];
                SetVerdict("\uE9D9", Theme.For(top), "유력 원인: " + string.Join(" / ", s.Tops.Select(c => Categories.Short(c))),
                    Categories.Advice(top, s.Wireless));
            }

            var list = new List<TileData>();
            for (int i = 0; i < s.Targets.Length; i++)
            {
                TargetView t = s.Targets[i];
                var d = new TileData();
                d.Label = t.Label;
                d.Address = t.Local ? t.Address : (t.Label == t.Address ? "외부 기준 서버" : t.Address);
                d.Dot = Theme.Series[i % Theme.Series.Length];
                if (t.Sent == 0)
                {
                    d.Value = "-";
                }
                else if (t.NoReply)
                {
                    d.Value = "응답 없음";
                    d.ValueColor = Theme.Muted;
                }
                else if (double.IsNaN(t.Rtt))
                {
                    d.Value = "손실";
                    d.ValueColor = Theme.Bad;
                }
                else
                {
                    d.Value = Math.Round(t.Rtt).ToString("0");
                    d.Unit = "ms";
                }
                // 공유기/통신사만 혼자 튀는 건 장비가 핑을 늦게 처리한 것일 수 있어, 실제 튐이 진행 중일 때만 강조한다.
                d.Alert = t.Spike && !s.Paused && (!t.Local || s.SpikingNow);
                if (d.Alert)
                {
                    d.Badge = "튐";
                    d.ValueColor = Theme.Bad;
                }
                d.Sub = t.NoReply
                    ? "핑을 막아 둔 서버라 판정에서 뺐어요"
                    : "평소 " + Fmt.Ms(t.Median) + " · 손실 " + t.LossPct.ToString("0.0", Fmt.Inv) + "%";
                list.Add(d);
            }
            if (force || !SameTiles(tiles.Tiles, list))
            {
                tiles.Tiles = list.ToArray();
                tiles.Invalidate();
            }

            // 시간 축이 움직이므로 그래프는 매초 다시 그린다. 이름과 색은 대상이 바뀔 때만 새로 만든다.
            chart.Points = app.Engine.CopyHistory();
            bool sameLabels = !force && chart.Labels.Length == s.Targets.Length && chart.Colors.Length == s.Targets.Length;
            for (int i = 0; sameLabels && i < s.Targets.Length; i++)
                sameLabels = chart.Labels[i] == s.Targets[i].Label;
            if (!sameLabels)
            {
                chart.Labels = s.Targets.Select(t => t.Label).ToArray();
                chart.Colors = s.Targets.Select((t, i) => Theme.Series[i % Theme.Series.Length]).ToArray();
            }
            chart.IntervalSeconds = app.Cfg.IntervalMs / 1000.0;
            chart.Invalidate();

            string upRate = Fmt.Rate(s.UpKBs), downRate = Fmt.Rate(s.DownKBs), cpu = s.Cpu.ToString("0") + "%";
            string[][] shown = stats.Items;
            if (force || shown.Length != 4 || shown[0][2] != upRate || shown[1][2] != downRate || shown[2][2] != cpu || shown[3][2] != duration)
            {
                stats.Items = new[]
                {
                    new[] { "\uE898", "이 PC 업로드", upRate },
                    new[] { "\uE896", "이 PC 다운로드", downRate },
                    new[] { "\uE950", "CPU", cpu },
                    new[] { "\uE916", "감시 시간", duration },
                };
                stats.Invalidate();
            }

            if (verdictDirty) verdict.Invalidate();
        }

        void SetVerdict(string glyph, Color tone, string title, string detail)
        {
            if (verdict.Glyph == glyph && verdict.Tone == tone && verdict.Title == title && verdict.Detail == detail) return;
            verdict.Glyph = glyph;
            verdict.Tone = tone;
            verdict.Title = title;
            verdict.Detail = detail;
            verdictDirty = true;
        }

        static bool SameTiles(TileData[] a, List<TileData> b)
        {
            if (a.Length != b.Count) return false;
            for (int i = 0; i < a.Length; i++)
            {
                TileData p = a[i], q = b[i];
                if (p.Label != q.Label || p.Address != q.Address || p.Value != q.Value || p.Unit != q.Unit || p.Sub != q.Sub ||
                    p.Badge != q.Badge || p.Dot != q.Dot || p.ValueColor != q.ValueColor || p.Alert != q.Alert) return false;
            }
            return true;
        }
    }

    sealed class EventsPage : Page
    {
        readonly SummaryCard summary = new SummaryCard();
        readonly EventList list = new EventList();
        MonitorEngine shownEngine;
        int shownCount = -1;
        DateTime summaryAt = DateTime.MinValue;
        readonly FlatButton admin = new FlatButton("관리자 권한으로 재시작", true);

        public EventsPage(TrayApp app)
        {
            Title = "튐 기록";
            Controls.Add(summary);
            Controls.Add(list);
            // 어떤 프로그램이 인터넷을 썼는지는 관리자 권한에서만 보여서, 그 답을 찾는 이 화면에도 버튼을 둔다.
            Controls.Add(admin);
            admin.Visible = !app.IsAdmin;
            admin.Click += delegate { app.RestartAsAdmin(); };
        }

        protected override void LayoutBody(Rectangle b)
        {
            int h = S(206);
            summary.SetBounds(b.X, b.Y, b.Width, h);
            list.SetBounds(b.X, b.Y + h + S(14), b.Width, Math.Max(S(80), b.Height - h - S(14)));
            admin.SetBounds(b.Right - admin.PreferredWidth, S(24), admin.PreferredWidth, S(34));
        }

        public override void UpdateView(TrayApp app, EngineSnapshot s, bool force)
        {
            MonitorEngine eng = app.Engine;
            if (eng != shownEngine)
            {
                shownEngine = eng;
                force = true;
            }
            SetSubtitle(s.EventCount == 0
                ? "아직 튐이 없어요 · 로그 " + eng.LogDir
                : "튐 " + s.EventCount + "회 · 줄을 누르면 판단 근거와 조치가 펼쳐져요 · 로그 " + eng.LogDir);
            if (force || s.EventCount != shownCount)
            {
                SpikeEvent[] evs = eng.CopyEvents();
                Array.Reverse(evs);
                list.SetEvents(evs);
                shownCount = s.EventCount;
                force = true;
            }
            // 구간별 통계는 전체 기록을 정렬하므로 5초에 한 번만.
            // 시계가 뒤로 조정되면 경과가 음수가 되므로 그때도 새로 그린다.
            double sinceSummary = (DateTime.Now - summaryAt).TotalSeconds;
            if (force || sinceSummary >= 5 || sinceSummary < 0)
            {
                summary.Data = eng.BuildSummary();
                summary.NetNote = s.NetUsageNote;
                summaryAt = DateTime.Now;
                summary.Invalidate();
            }
        }
    }

    sealed class ChecksPage : Page
    {
        readonly PathCard path = new PathCard();
        readonly FindingList list = new FindingList();
        readonly FlatButton recheck = new FlatButton("다시 점검", false);
        readonly FlatButton admin = new FlatButton("관리자 권한으로 재시작", true);
        MonitorEngine shownEngine;
        int shownVersion = -1;

        public ChecksPage(TrayApp app)
        {
            Title = "점검 결과";
            Controls.Add(path);
            Controls.Add(list);
            Controls.Add(recheck);
            Controls.Add(admin);
            admin.Visible = !app.IsAdmin;
            recheck.Click += delegate
            {
                recheck.Enabled = false;
                recheck.Text = "점검 중...";
                app.Recheck();
            };
            admin.Click += delegate { app.RestartAsAdmin(); };
        }

        protected override void LayoutBody(Rectangle b)
        {
            int ph = S(110), bh = S(40);
            path.SetBounds(b.X, b.Y, b.Width, ph);
            recheck.SetBounds(b.X, b.Bottom - bh, Math.Max(recheck.PreferredWidth, S(120)), bh);
            admin.SetBounds(recheck.Right + S(10), b.Bottom - bh, admin.PreferredWidth, bh);
            int ly = b.Y + ph + S(14);
            list.SetBounds(b.X, ly, b.Width, Math.Max(S(60), b.Bottom - bh - S(14) - ly));
        }

        public void RecheckDone()
        {
            recheck.Enabled = true;
            recheck.Text = "다시 점검";
        }

        public override void UpdateView(TrayApp app, EngineSnapshot s, bool force)
        {
            if (app.Engine != shownEngine)
            {
                shownEngine = app.Engine;
                force = true;
            }
            SetSubtitle(s.ChecksAt == DateTime.MinValue
                ? "랜카드와 윈도우 설정을 확인하는 중이에요"
                : "마지막 점검 " + s.ChecksAt.ToString("HH:mm:ss") + " · 경고 " + s.WarnCount + "개");
            if (force || s.FindingsVersion != shownVersion)
            {
                list.SetItems(app.Engine.CopyFindings());
                shownVersion = s.FindingsVersion;
            }
            if (force || path.Nodes != s.PathNodes)
            {
                path.Nodes = s.PathNodes;
                path.Note = s.PathNote;
                path.Invalidate();
            }
        }
    }

    sealed class SettingsPage : Page
    {
        static readonly string[,] Rows =
        {
            { "외부 기준 서버", "쉼표로 여러 개. 전부 동시에 튈 때만 '튐'으로 봐요. 게임 서버는 핑을 막아 둔 경우가 많아서, 넣어도 응답이 없으면 자동으로 빠져요." },
            { "튐 기준 (ms)", "외부 핑이 평소보다 이만큼 늘면 '튐'으로 기록해요. 5~1000" },
            { "측정 간격 (ms)", "핑을 보내는 간격이에요. 짧을수록 촘촘하지만 기록이 많아져요. 200~10000" },
        };

        readonly TrayApp app;
        readonly InputBox targets = new InputBox();
        readonly InputBox spike = new InputBox();
        readonly InputBox interval = new InputBox();
        readonly Toggle tray = new Toggle("실행할 때 창 없이 트레이 아이콘으로만 시작");
        readonly Toggle autoSetup = new Toggle("관리자로 실행하면 최적화 설정을 자동으로 (게임 전 점검 고치기 · 게임 등록)");
        readonly FlatButton save = new FlatButton("저장하고 감시 다시 시작", true);
        readonly FlatButton logs = new FlatButton("로그 폴더 열기", false);
        readonly FlatButton update = new FlatButton("업데이트 확인", false);
        Rectangle card;
        readonly int[] rowY = new int[3];
        int statusY;
        string status = "";
        Color statusColor = Theme.Sub;
        string updateStatus = "";   // 마지막으로 그린 업데이트 상태 (바뀔 때만 다시 그린다)

        public SettingsPage(TrayApp app)
        {
            this.app = app;
            Title = "설정";
            tray.BackColor = Theme.Card;
            autoSetup.BackColor = Theme.Card;
            Controls.Add(targets);
            Controls.Add(spike);
            Controls.Add(interval);
            Controls.Add(tray);
            Controls.Add(autoSetup);
            Controls.Add(save);
            Controls.Add(logs);
            Controls.Add(update);
            save.Click += delegate { Save(); };
            logs.Click += delegate { app.OpenLogs(); };
            update.Click += delegate { app.UpdateAction(); };
        }

        protected override void LayoutBody(Rectangle b)
        {
            int w = Math.Min(b.Width, S(760));
            int rowH = S(104);
            card = new Rectangle(b.X, b.Y, w, S(20) + rowH * 3 + S(52) + S(34));
            int x = card.X + S(24), iw = card.Width - S(48);
            for (int i = 0; i < 3; i++) rowY[i] = card.Y + S(20) + i * rowH;
            targets.SetBounds(x, rowY[0] + S(54), iw, S(40));
            spike.SetBounds(x, rowY[1] + S(54), S(180), S(40));
            interval.SetBounds(x, rowY[2] + S(54), S(180), S(40));
            tray.SetBounds(x, card.Y + S(20) + rowH * 3, iw, S(32));
            autoSetup.SetBounds(x, card.Y + S(20) + rowH * 3 + S(34), iw, S(32));
            int by = card.Bottom + S(18);
            save.SetBounds(card.X, by, save.PreferredWidth, S(40));
            logs.SetBounds(save.Right + S(10), by, logs.PreferredWidth, S(40));
            update.SetBounds(logs.Right + S(10), by, update.PreferredWidth, S(40));
            statusY = by + S(54);
        }

        protected override void RenderBody(Graphics g)
        {
            if (card.Width <= 0) return;
            Theme.Box(g, card, Theme.Card, Theme.Border, S(16));
            for (int i = 0; i < 3; i++)
            {
                Theme.Draw(g, Rows[i, 0], Theme.Bold(10f), Theme.Text, new Rectangle(card.X + S(24), rowY[i], card.Width - S(48), S(22)), Theme.L);
                Theme.Draw(g, Rows[i, 1], Theme.Ui(8.5f), Theme.Sub, new Rectangle(card.X + S(24), rowY[i] + S(24), card.Width - S(48), S(24)), Theme.L);
            }
            int w = Width - card.X - S(28);
            Theme.Draw(g, status, Theme.Ui(9f), statusColor, new Rectangle(card.X, statusY, w, S(22)), Theme.L);
            Theme.Draw(g, "설정 파일  " + Settings.FilePath, Theme.Ui(8f), Theme.Muted, new Rectangle(card.X, statusY + S(30), w, S(18)), Theme.L);
            Theme.Draw(g, "로그 폴더  " + Settings.LogRoot, Theme.Ui(8f), Theme.Muted, new Rectangle(card.X, statusY + S(50), w, S(18)), Theme.L);
            Theme.Draw(g, "버전  " + AppVersion.Text + (updateStatus.Length > 0 ? "  ·  " + updateStatus : ""), Theme.Ui(8f), Theme.Muted, new Rectangle(card.X, statusY + S(70), w, S(18)), Theme.L);
        }

        public override void UpdateView(TrayApp app, EngineSnapshot s, bool force)
        {
            // 업데이트 상태와 단추 글자는 바뀌었을 때만 다시 그린다.
            string text = app.UpdateActionText;
            if (update.Text != text)
            {
                update.Text = text;
                PerformLayout();   // 단추 폭이 글자에 맞춰 달라진다
            }
            if (updateStatus != app.UpdateStatus)
            {
                updateStatus = app.UpdateStatus;
                Invalidate();
            }
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            // 화면에 들어올 때만 저장된 값으로 채운다 (고치던 중인 입력을 강제 새로 고침이 덮어쓰지 않게).
            if (Visible) Load(app.Cfg);
        }

        void Load(Settings c)
        {
            targets.Value = string.Join(", ", c.Targets);
            spike.Value = c.SpikeMs.ToString();
            interval.Value = c.IntervalMs.ToString();
            tray.Checked = c.StartInTray;
            autoSetup.Checked = c.AutoSetup;
        }

        void Save()
        {
            // 읽지 못한 채 기본값으로 도는 중이면 저장이 원래 파일을 덮어쓴다.
            if (app.Cfg.LoadFailed)
            {
                ShowStatus("설정 파일을 읽지 못한 상태라 저장하지 않았어요. 앱을 다시 켜 주세요", Theme.Bad);
                return;
            }
            string[] t = Settings.ParseTargets(targets.Value);
            int sp, iv;
            if (t.Length == 0)
            {
                ShowStatus("외부 기준 서버를 하나 이상 넣어 주세요", Theme.Bad);
                return;
            }
            if (!int.TryParse(spike.Value.Trim(), out sp) || sp < 5 || sp > 1000)
            {
                ShowStatus("튐 기준은 5~1000 사이 숫자로 넣어 주세요", Theme.Bad);
                return;
            }
            if (!int.TryParse(interval.Value.Trim(), out iv) || iv < 200 || iv > 10000)
            {
                ShowStatus("측정 간격은 200~10000 사이 숫자로 넣어 주세요", Theme.Bad);
                return;
            }
            Settings c = app.Cfg.Clone();   // 게임 모드 설정은 최적화 화면 몫이라 그대로 둔다
            c.Targets = t;
            c.SpikeMs = sp;
            c.IntervalMs = iv;
            c.StartInTray = tray.Checked;
            c.AutoSetup = autoSetup.Checked;
            try
            {
                app.ApplySettings(c);
            }
            catch (Exception ex)
            {
                ShowStatus("저장하지 못했어요: " + ex.Message, Theme.Bad);
                return;
            }
            Load(c);
            ShowStatus("저장했어요. 감시를 새로 시작했어요 (" + DateTime.Now.ToString("HH:mm:ss") + ")", Theme.Ok);
        }

        void ShowStatus(string text, Color c)
        {
            status = text;
            statusColor = c;
            Invalidate();
        }
    }
}
