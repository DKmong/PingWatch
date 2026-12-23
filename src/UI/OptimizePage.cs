using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace PingWatch
{
    // 최적화: 왼쪽은 게임 모드(게임 중 자동 적용), 오른쪽은 점검 항목 바로 고치기와 ipTIME 공유기 QoS 도우미.
    sealed class OptimizePage : Page
    {
        readonly TrayApp app;
        readonly Toggle autoLimit = new Toggle("업로드 많은 프로그램 자동 제한");
        readonly Toggle powerBoost = new Toggle("전원 고성능 (노트북은 발열 주의)");
        readonly Toggle priority = new Toggle("와이파이일 때 게임 통신 우선 표시");
        readonly InputBox games = new InputBox();
        readonly InputBox apps = new InputBox();
        readonly InputBox mbps = new InputBox();
        readonly InputBox never = new InputBox();
        readonly FlatButton findGames = new FlatButton("설치된 게임 찾기", false);
        readonly FlatButton save = new FlatButton("저장", true);
        readonly FlatButton now = new FlatButton("지금 켜기", false);
        readonly FlatButton admin = new FlatButton("관리자로 재시작", true);
        // 바로 고치기 버튼 (항목 종류별). 주사율은 직접 바꾸지 않고 윈도우 설정을 연다.
        static readonly string[] FixKinds = { "refresh", "mouse", "wingamemode", "gamebar", "adapter", "do" };
        readonly Dictionary<string, FlatButton> fixButtons = new Dictionary<string, FlatButton>();
        readonly FlatButton router = new FlatButton("관리 화면 열기", false);
        readonly FlatButton lineTest = new FlatButton("회선 검사", false);

        const float FixRowH = 56;
        Rectangle left, fixCard, routerCard, statusBox;
        int yGames, yApps, yNever, yFixRows;
        string saveMsg = "", fixMsg = "";
        Color saveColor = Theme.Sub, fixColor = Theme.Sub;
        FixInfo fix = new FixInfo();
        List<FixItem> fixRows = new List<FixItem>();
        int otherDeviceSpikes;
        bool noRouter;   // 그릴 때 쓰는 값 (공유기 없는 연결). UpdateView에서 읽어 둔다.
        bool fixing;
        // 마지막으로 적용한 버튼 표시 여부. Control.Visible은 화면이 숨겨져 있으면 false로 읽혀서 따로 기억한다.
        readonly Dictionary<string, bool> fixShown = new Dictionary<string, bool>();
        bool placedFixing;
        MonitorEngine shownEngine;
        int shownCount = -1;
        // 그릴 때 쓰는 게임 모드 값. UpdateView에서 한 번 읽어 두고, 달라졌을 때만 다시 그린다.
        GameMode.Phase gmState = GameMode.Phase.Off;
        string gmSummary = "", gmProblems = "";
        bool gmPending, gmManual;

        public OptimizePage(TrayApp app)
        {
            this.app = app;
            Title = "최적화";
            // 카드 위에 놓이는 컨트롤은 둥근 모서리 바깥이 카드 색이어야 티가 안 난다.
            foreach (string kind in FixKinds)
            {
                string k = kind;
                var b = new FlatButton(k == "refresh" ? "설정 열기" : "고치기", k != "refresh");
                b.Click += delegate { OnFixClick(k); };
                fixButtons[k] = b;
            }
            foreach (Control c in new Control[] { autoLimit, powerBoost, priority, findGames, save, now, router, lineTest }.Concat(fixButtons.Values))
                c.BackColor = Theme.Card;
            admin.BackColor = Theme.CardHi;
            foreach (Control c in new Control[] { admin, games, findGames, autoLimit, powerBoost, priority, apps, mbps, never, save, now, router, lineTest }
                                     .Concat(fixButtons.Values))
                Controls.Add(c);
            admin.Visible = !app.IsAdmin;
            admin.Click += delegate { app.RestartAsAdmin(); };
            // 꺼져 있을 때의 설명에 이 두 토글의 상태가 들어간다.
            powerBoost.Click += delegate { Invalidate(); };
            priority.Click += delegate { Invalidate(); };
            save.Click += delegate { Save(); };
            now.Click += delegate { app.ToggleGameMode(); };
            findGames.Click += delegate { PickGames(); };
            lineTest.Click += delegate
            {
                using (var dlg = new LineTestForm(app)) dlg.ShowDialog(FindForm());
                Invalidate();   // 잰 값이 아래 단계에 들어간다
            };
            router.Click += delegate
            {
                if (string.IsNullOrEmpty(fix.Gateway)) return;
                // 직접 띄우면 새로 뜨는 브라우저가 이 프로세스의 낮은 우선순위를 물려받으므로 셸을 거친다.
                try { Process.Start("explorer.exe", "\"http://" + fix.Gateway + "\""); }
                catch { }
            };
        }

        // 설치된 게임을 찾아 체크 목록으로 보여 주고, 고른 결과로 게임 칸을 바꾼다 (저장은 사용자가).
        // 직접 적어 넣은 이름은 그대로 두고, 이번에 찾은 게임만 체크 상태에 따라 넣거나 뺀다.
        void PickGames()
        {
            using (var dlg = new GamePickerForm(Settings.ParseExeList(games.Value)))
            {
                if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
                // 창이 떠 있는 동안 앱이 칸에 게임을 더했을 수 있어 지금 값으로 합친다.
                var scanned = new HashSet<string>(dlg.ScannedExes, StringComparer.OrdinalIgnoreCase);
                IEnumerable<string> merged = Settings.ParseExeList(games.Value).Where(n => !scanned.Contains(n)).Concat(dlg.CheckedExes)
                                                     .Distinct(StringComparer.OrdinalIgnoreCase);
                games.Value = string.Join(", ", merged);
            }
            ShowSave("고른 게임을 게임 칸에 넣었어요. 저장을 눌러야 적용돼요", Theme.Warn);
        }

        void RunFix(string kind)
        {
            fixing = true;
            foreach (FlatButton b in fixButtons.Values) b.Enabled = false;
            ShowFixMessage("고치는 중이에요...", Theme.Sub);
            app.RunFix(kind, result =>
            {
                fixing = false;
                foreach (FlatButton b in fixButtons.Values) b.Enabled = true;
                ShowFixMessage(result, result == "고쳤어요" ? Theme.Ok : Theme.Bad);
            });
        }

        public void ShowFixMessage(string text, Color color)
        {
            fixMsg = text ?? "";
            fixColor = color;
            PerformLayout();   // 긴 말은 두 줄이 되어 카드가 늘어난다
            Invalidate();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            // 화면에 들어올 때만 저장된 값으로 채운다 (고치던 중인 입력을 1초마다 덮어쓰지 않게).
            if (Visible) ReloadSettings();
        }

        // 앱이 스스로 찾은 게임을 게임 칸에만 보탠다 (다른 칸에서 고치던 입력은 그대로 둔다).
        public void AddGames(IEnumerable<string> exes)
        {
            games.Value = string.Join(", ", Settings.ParseExeList(games.Value).Concat(exes).Distinct(StringComparer.OrdinalIgnoreCase));
        }

        // 입력 칸을 저장된 설정으로 다시 채운다.
        void ReloadSettings()
        {
            Settings c = app.Cfg;
            autoLimit.Checked = c.AutoLimit;
            powerBoost.Checked = c.PowerBoost;
            priority.Checked = c.GamePriority;
            games.Value = string.Join(", ", c.Games);
            apps.Value = string.Join(", ", c.LimitApps);
            mbps.Value = c.LimitMbps.ToString();
            never.Value = string.Join(", ", c.NeverLimit);
            Invalidate();
        }

        void Save()
        {
            // 읽지 못한 채 기본값으로 도는 중이면 저장이 원래 파일을 덮어쓴다.
            if (app.Cfg.LoadFailed)
            {
                ShowSave("설정 파일을 읽지 못한 상태라 저장하지 않았어요. 앱을 다시 켜 주세요", Theme.Bad);
                return;
            }
            // 게임 칸은 비어 있어도 된다 (게임 모드는 게임 없이도 켤 수 있다).
            string[] g = Settings.ParseExeList(games.Value);
            string[] a = Settings.ParseExeList(apps.Value);
            string[] nv = Settings.ParseExeList(never.Value);
            int m;
            if (!int.TryParse(mbps.Value.Trim(), out m) || m < 1 || m > 1000)
            {
                ShowSave("업로드 상한은 1~1000 사이 숫자로 넣어 주세요", Theme.Bad);
                return;
            }
            Settings c = app.Cfg.Clone();
            c.Games = g;
            c.LimitApps = a;
            c.LimitMbps = m;
            c.AutoLimit = autoLimit.Checked;
            c.PowerBoost = powerBoost.Checked;
            c.GamePriority = priority.Checked;
            c.NeverLimit = nv;
            try { app.SaveSettingsOnly(c); }
            catch (Exception ex)
            {
                ShowSave("저장하지 못했어요: " + ex.Message, Theme.Bad);
                return;
            }
            games.Value = string.Join(", ", g);
            apps.Value = string.Join(", ", a);
            never.Value = string.Join(", ", nv);
            ShowSave(app.Game.State == GameMode.Phase.On ? "저장했어요. 바뀐 설정은 게임 모드를 다음에 켤 때부터 적용돼요" : "저장했어요", Theme.Ok);
        }

        void ShowSave(string text, Color c)
        {
            saveMsg = text;
            saveColor = c;
            Invalidate();
        }

        protected override void LayoutBody(Rectangle b)
        {
            int gap = S(14);
            int lw = (b.Width - gap) / 2;
            left = new Rectangle(b.X, b.Y, lw, b.Height);
            int rx = left.Right + gap, rw = b.Right - rx;
            // 고칠 항목 수만큼 늘린다 (최대 6줄). 남는 높이는 공유기 도우미가 쓴다.
            fixCard = new Rectangle(rx, b.Y, rw, S(70) + Math.Max(1, fixRows.Count) * S(FixRowH) + S(14) + Math.Max(S(16), Theme.WrapHeight(fixMsg, Theme.Ui(8.5f), rw - S(40))));
            routerCard = new Rectangle(rx, fixCard.Bottom + gap, rw, Math.Max(S(120), b.Bottom - fixCard.Bottom - gap));

            int x = left.X + S(20), w = left.Width - S(40);
            statusBox = new Rectangle(x, left.Y + S(48), w, app.IsAdmin ? S(88) : S(112));   // 관리자가 아니면 안내 아래에 단추가 들어간다
            admin.SetBounds(statusBox.X + S(34), statusBox.Bottom - S(42), admin.PreferredWidth, S(32));
            // 작은 창(최소 높이)에서도 아래 버튼과 겹치지 않게 촘촘히 쌓는다.
            yGames = statusBox.Bottom + S(10);
            int findW = findGames.PreferredWidth;
            games.SetBounds(x, yGames + S(18), w - findW - S(10), S(36));
            findGames.SetBounds(x + w - findW, yGames + S(18), findW, S(36));
            int yt = yGames + S(64);
            autoLimit.SetBounds(x, yt, w, S(24));
            powerBoost.SetBounds(x, yt + S(26), w, S(24));
            priority.SetBounds(x, yt + S(52), w, S(24));
            yApps = yt + S(84);
            int mw = S(96);
            apps.SetBounds(x, yApps + S(18), w - mw - S(10), S(36));
            mbps.SetBounds(x + w - mw, yApps + S(18), mw, S(36));
            yNever = yApps + S(60);
            never.SetBounds(x, yNever + S(18), w, S(36));
            int by = left.Bottom - S(20) - S(38);
            save.SetBounds(x, by, Math.Max(S(90), save.PreferredWidth), S(38));
            now.SetBounds(save.Right + S(10), by, Math.Max(S(120), now.PreferredWidth), S(38));

            yFixRows = fixCard.Y + S(70);
            PlaceFixButtons();
            router.SetBounds(routerCard.Right - S(20) - router.PreferredWidth, routerCard.Y + S(66), router.PreferredWidth, S(30));
            lineTest.SetBounds(router.Left, routerCard.Y + S(100), router.Width, S(30));
        }

        void OnFixClick(string kind)
        {
            if (kind == "refresh")
            {
                // 주사율은 모니터마다 지원 범위가 달라 직접 바꾸지 않는다 (잘못 바꾸면 화면이 꺼질 수 있다).
                try
                {
                    Process.Start("ms-settings:display-advanced");
                    ShowFixMessage("'새로 고침 빈도'를 가장 높은 값으로 고르면 자동으로 다시 확인해요", Theme.Sub);
                }
                catch { ShowFixMessage("설정을 열지 못했어요: 설정 > 시스템 > 디스플레이 > 고급 디스플레이", Theme.Bad); }
                return;
            }
            if (AutoSetupBlocks()) return;
            if (kind == "adapter" &&
                MessageBox.Show(FindForm(), "랜카드를 다시 시작해서 인터넷이 몇 초 끊겨요.\n게임 중이 아닐 때 하세요. 계속할까요?", "랜카드 절전 끄기",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            // 확인 창이 떠 있는 동안에도 타이머가 돌아 자동 설정이 시작됐을 수 있다.
            if (kind == "adapter" && AutoSetupBlocks()) return;
            RunFix(kind);
        }

        // 자동 설정이 같은 항목을 고치는 중이면 겹쳐 돌리지 않는다.
        bool AutoSetupBlocks()
        {
            if (!app.AutoSetupBusy) return false;
            ShowFixMessage("자동 설정이 고치는 중이에요. 끝나면 다시 눌러 주세요", Theme.Sub);
            return true;
        }

        // 걸린 항목만 위에서부터 차례로 보여 준다. 관리자 권한이 필요한 항목은 관리자가 아니면 버튼 대신 안내를 그린다.
        // 표시 여부는 달라진 버튼만 바꾼다 (숨겼다 다시 보이면 버튼마다 레이아웃과 다시 그리기가 돈다).
        void PlaceFixButtons()
        {
            int fx = fixCard.X + S(20), fw = fixCard.Width - S(40);
            placedFixing = fixing;
            foreach (string kind in FixKinds)
            {
                FlatButton b = fixButtons[kind];
                int at = -1;
                if (fix.Checked)
                {
                    for (int i = 0; i < fixRows.Count; i++)
                    {
                        if (fixRows[i].Kind == kind)
                        {
                            at = i;
                            break;
                        }
                    }
                }
                bool want = false;
                if (at >= 0)
                {
                    int bw = Math.Max(S(76), b.PreferredWidth);
                    b.SetBounds(fx + fw - bw, yFixRows + at * S(FixRowH) + S(6), bw, S(32));
                    if (b.Enabled == fixing) b.Enabled = !fixing;
                    want = !fixRows[at].NeedAdmin || app.IsAdmin;
                }
                bool shown;
                if (fixShown.TryGetValue(kind, out shown) && shown == want) continue;
                fixShown[kind] = want;
                b.Visible = want;
            }
        }

        public override void UpdateView(TrayApp app, EngineSnapshot s, bool force)
        {
            MonitorEngine eng = app.Engine;
            bool dirty = force;
            bool engineChanged = eng != shownEngine;
            shownEngine = eng;

            FixInfo fi = eng.CopyFixInfo();
            bool nr = Categories.NoRouter;
            if (force || !ReferenceEquals(fi, fix) || nr != noRouter)
            {
                fix = fi;
                noRouter = nr;
                List<FixItem> rows = fix.Items();
                bool resize = rows.Count != fixRows.Count;
                fixRows = rows;
                if (resize) PerformLayout();   // 카드 높이가 바뀐다
                PlaceFixButtons();
                // 공유기가 없으면 열 관리 화면도 없다.
                router.Visible = !noRouter && !string.IsNullOrEmpty(fix.Gateway);
                dirty = true;
            }
            else if (fixing != placedFixing) PlaceFixButtons();

            // 튐의 종류는 목록에 들어갈 때 정해지고 그 뒤로 안 바뀌므로, 횟수가 달라졌을 때만 다시 센다.
            if (force || engineChanged || s.EventCount != shownCount)
            {
                SpikeEvent[] evs = eng.CopyEvents();
                int n = 0;
                for (int i = 0; i < evs.Length; i++)
                    if (evs[i].Kind == SpikeKinds.Home) n++;
                shownCount = s.EventCount;
                if (n != otherDeviceSpikes)
                {
                    otherDeviceSpikes = n;
                    dirty = true;
                }
            }

            GameMode gm = app.Game;
            GameMode.Phase state = gm.State;
            string summary = gm.Summary ?? "", problems = gm.Problems ?? "";
            bool pending = gm.PendingRestore, manual = gm.Manual;
            if (state != gmState || summary != gmSummary || problems != gmProblems || pending != gmPending || manual != gmManual)
            {
                gmState = state;
                gmSummary = summary;
                gmProblems = problems;
                gmPending = pending;
                gmManual = manual;
                dirty = true;
            }
            if (dirty) now.Text = manual ? "끄기" : "지금 켜기";
            if (dirty) Invalidate();
        }

        protected override void RenderBody(Graphics g)
        {
            if (left.Width <= 0) return;
            RenderGameMode(g);
            RenderFixes(g);
            RenderRouter(g);
        }

        void RenderGameMode(Graphics g)
        {
            Theme.Box(g, left, Theme.Card, Theme.Border, S(16));
            int x = left.X + S(20), w = left.Width - S(40);
            Theme.Draw(g, "게임 모드", Theme.Bold(11f), Theme.Text, new Rectangle(x, left.Y + S(16), w, S(26)), Theme.L);

            Color dot;
            string title, detail;
            switch (gmState)
            {
                case GameMode.Phase.On:
                    dot = Theme.Ok;
                    title = "켜짐 · 게임이 끝나면 직접 꺼 주세요";
                    detail = gmSummary + (gmProblems.Length > 0 ? " · " + gmProblems : "");
                    break;
                case GameMode.Phase.Failed:
                    dot = Theme.Bad;
                    title = "게임 모드를 켜지 못했어요";
                    detail = gmProblems.Length > 0 ? gmProblems : gmSummary;
                    break;
                case GameMode.Phase.Busy:
                    dot = Theme.Accent;
                    title = "윈도우 설정을 바꾸는 중이에요";
                    detail = "몇 초 걸려요";
                    break;
                case GameMode.Phase.NeedAdmin:
                    dot = Theme.Warn;
                    title = "관리자 권한이 필요해요";
                    detail = "관리자로 실행해야 게임 모드가 켜져요";
                    break;
                default:
                    dot = Theme.Muted;
                    title = "꺼짐 · 게임할 때 '지금 켜기'를 눌러요";
                    // 켜면 하는 일. 끄면 모두 원래대로 돌아간다. 되돌리다 실패했으면 그 내용을 대신 보여 준다.
                    detail = gmSummary.Length > 0 ? gmSummary
                        : "업로드·업데이트 제한" + (powerBoost.Checked ? ", 전원 고성능" : "") + ", 백그라운드 우선순위 낮춤" +
                          (priority.Checked ? ", 와이파이면 게임 통신 우선 표시" : "") + " · 끄면 원래대로";
                    break;
            }
            if (gmPending)
            {
                // 지난번에 켜진 채로 꺼졌는데 관리자가 아니라 되돌리지 못한 상태.
                dot = Theme.Warn;
                title = "지난번 설정이 아직 안 되돌려졌어요";
                detail = "관리자로 실행하면 자동으로 되돌려요";
            }
            else if (!app.IsAdmin && gmState != GameMode.Phase.NeedAdmin)
            {
                dot = Theme.Warn;
                title = "관리자 권한이 필요해요";
                detail = "업로드·업데이트 제한과 우선순위 조절은 윈도우가 관리자에게만 허락해요";
            }
            Theme.Box(g, statusBox, Theme.CardHi, Color.Transparent, S(12));
            Theme.Dot(g, statusBox.X + S(20), statusBox.Y + S(24), S(10), dot);
            int tw = statusBox.Width - S(40), dy = statusBox.Y + S(36);
            Theme.Draw(g, title, Theme.Bold(10f), Theme.Text, new Rectangle(statusBox.X + S(34), statusBox.Y + S(12), tw, S(24)), Theme.L);
            Theme.Draw(g, detail, Theme.Ui(8.5f), Theme.Sub, new Rectangle(statusBox.X + S(34), dy, tw, (app.IsAdmin ? statusBox.Bottom - S(4) : admin.Top - S(2)) - dy), Theme.Fold);

            Theme.Draw(g, "게임 · 제한에서 빼고 켜진 동안 버벅임을 기록해요", Theme.Ui(8.5f), Theme.Sub, new Rectangle(x, yGames, w, S(18)), Theme.L);
            Theme.Draw(g, "항상 제한할 프로그램", Theme.Ui(8.5f), Theme.Sub, new Rectangle(x, yApps, apps.Width, S(18)), Theme.L);
            Theme.Draw(g, "상한 Mbps", Theme.Ui(8.5f), Theme.Sub, new Rectangle(mbps.Left, yApps, mbps.Width, S(18)), Theme.L);
            Theme.Draw(g, "자동 제한·우선순위에서 뺄 프로그램 (방송·음성 등)", Theme.Ui(8.5f), Theme.Sub, new Rectangle(x, yNever, w, S(18)), Theme.L);
            int mh = Math.Min(S(48), Theme.WrapHeight(saveMsg, Theme.Ui(8.5f), w));
            Theme.Draw(g, saveMsg, Theme.Ui(8.5f), saveColor, new Rectangle(x, save.Top - S(6) - mh, w, mh), Theme.Fold);
        }

        void RenderFixes(Graphics g)
        {
            Rectangle r = fixCard;
            Theme.Box(g, r, Theme.Card, Theme.Border, S(16));
            int x = r.X + S(20), w = r.Width - S(40);
            Theme.Draw(g, "게임 전 점검 · 바로 고치기", Theme.Bold(11f), Theme.Text, new Rectangle(x, r.Y + S(16), w, S(26)), Theme.L);
            Theme.Draw(g, "버튼 하나로 고쳐요 · 한 번만 하면 돼요", Theme.Ui(8.5f), Theme.Sub, new Rectangle(x, r.Y + S(42), w, S(18)), Theme.L);

            int y = yFixRows;
            if (!fix.Checked)
                Theme.Draw(g, "점검이 끝나면 여기에 보여요", Theme.Ui(9f), Theme.Muted, new Rectangle(x, y, w, S(22)), Theme.L);
            else if (fixRows.Count == 0)
                Theme.Draw(g, "고칠 항목이 없어요\n주사율 · 마우스 · 게임 모드 · 게임 바 · 랜카드 절전 · 전송 최적화 모두 정상", Theme.Ui(9f), Theme.Ok,
                    new Rectangle(x, y, w, S(54)), Theme.Wrap);
            else
            {
                for (int i = 0; i < fixRows.Count; i++)
                {
                    FixItem row = fixRows[i];
                    int ry = yFixRows + i * S(FixRowH);
                    int bw = Math.Max(S(76), fixButtons[row.Kind].PreferredWidth);
                    int rtw = w - bw - S(12);
                    Theme.Draw(g, row.Title, Theme.Bold(9.5f), Theme.Text, new Rectangle(x, ry, rtw, S(20)), Theme.L);
                    Theme.Draw(g, row.Desc, Theme.Ui(8.5f), Theme.Sub, new Rectangle(x, ry + S(20), rtw, S(31)), Theme.Fold);
                    if (row.NeedAdmin && !app.IsAdmin)
                        Theme.Draw(g, "관리자 필요", Theme.Ui(8.5f), Theme.Warn, new Rectangle(x + w - S(80), ry + S(6), S(80), S(32)), Theme.R);
                }
            }
            int my = yFixRows + Math.Max(1, fixRows.Count) * S(FixRowH);
            Theme.Draw(g, fixMsg, Theme.Ui(8.5f), fixColor, new Rectangle(x, my, w, r.Bottom - S(12) - my), Theme.Wrap);
        }

        void RenderRouter(Graphics g)
        {
            Rectangle r = routerCard;
            Theme.Box(g, r, Theme.Card, Theme.Border, S(16));
            int x = r.X + S(20), w = r.Width - S(40);
            Theme.Draw(g, "공유기 QoS 도우미 · ipTIME", Theme.Bold(11f), Theme.Text, new Rectangle(x, r.Y + S(16), w, S(26)), Theme.L);
            Theme.Draw(g, "다른 기기가 회선을 꽉 채우지 못하게 막아요", Theme.Ui(8.5f), Theme.Sub, new Rectangle(x, r.Y + S(42), w, S(18)), Theme.L);
            int infoW = w - router.Width - S(4);   // MAC 주소는 공유기에 옮겨 적어야 해서 끝까지 보여야 한다
            Theme.Draw(g, "이 PC " + (fix.Ip ?? "-"), Theme.Ui(9f), Theme.Text, new Rectangle(x, r.Y + S(66), infoW, S(20)), Theme.L);
            Theme.Draw(g, "MAC " + (fix.Mac ?? "-"), Theme.Ui(9f), Theme.Text, new Rectangle(x, r.Y + S(86), infoW, S(20)), Theme.L);
            Theme.Draw(g, noRouter ? "공유기 없이 바로 연결됨" : "공유기 " + (fix.Gateway ?? "-"), Theme.Ui(9f), Theme.Text, new Rectangle(x, r.Y + S(106), infoW, S(20)), Theme.L);

            // 회선 검사를 했으면 잰 속도로 계산한 숫자를 그대로 넣을 수 있게 보여 준다.
            LineTestResult line = app.Line;
            bool numbers = line != null && line.HasQos;
            string[] steps =
            {
                "① 수동 IP 할당: 위 MAC에 이 IP를 고정",
                "② QoS 설정: 실행, 전체 대역폭 = " + (numbers ? "다운 " + LineTestResult.Qos(line.DownMbps) + " · 업 " + LineTestResult.Qos(line.UpMbps) + "Mbps"
                    : line == null ? "'회선 검사' 속도의 90%" : line.Wireless ? "유선으로 검사한 속도의 90%" : "가입한 상품 속도의 90%"),
                "③ 사용자 규칙: 이 PC 최소 보장 (다운 5 · 업 2Mbps)",
                "④ 사용자 규칙: 다른 기기 IP 범위 최대 제한 (업로드 " + (numbers ? Math.Max(1, (int)(line.UpMbps * 0.75)) + "Mbps" : "70~80%") + ")",
                "⑤ 켠 뒤 '회선 검사'를 다시 해서 핑이 덜 늘어나는지 확인",
            };
            int y = r.Y + S(136);
            if (noRouter)
            {
                // 설정할 공유기가 없으므로 단계와 권고 대신 안내 한 줄만.
                Theme.Draw(g, "공유기가 없는 연결이라 쓸 일이 없어요", Theme.Ui(8.5f), Theme.Muted, new Rectangle(x, y, w, S(18)), Theme.L);
                return;
            }
            bool wantQos = line != null ? line.NeedsQos : otherDeviceSpikes > 0;
            string hint = line != null
                ? (line.NeedsQos ? "크게 쓰는 동안 핑이 " + Fmt.Ms(line.Rise) + " 늘어요. " + (line.Wireless ? "유선으로 다시 검사하면 QoS 숫자를 알려 드려요" : "공유기 QoS를 권해요")
                    : line.OwnLimit ? "이 PC가 낼 수 있는 속도까지는 핑이 거의 안 늘어요" : "회선을 꽉 채워도 핑이 거의 안 늘어요. QoS는 필요 없어요")
                : otherDeviceSpikes > 0
                ? "최근 '다른 기기·통신사' 튐 " + otherDeviceSpikes + "회: 다른 기기 영향인지 '회선 검사'로 확인해 보세요"
                : "아직 다른 기기 영향으로 보이는 튐은 없어요";
            int hintH = Theme.WrapHeight(hint, Theme.Ui(8.5f), w);
            if (r.Bottom - S(14) - hintH < y) return;   // 고칠 항목이 많아 자리가 없다. 그것부터 고치면 다시 보인다
            int limit = r.Bottom - S(14) - hintH - S(8);
            int[] hs = steps.Select(st => Theme.WrapHeight(st, Theme.Ui(8.5f), w)).ToArray();
            bool all = y + hs.Sum() + S(4) * (hs.Length - 1) <= limit;
            for (int i = 0; i < steps.Length; i++)
            {
                // 창이 작아서 다 못 보여 주면 더 있다는 것을 알린다.
                if (!all && y + hs[i] + S(20) > limit)
                {
                    if (y + S(16) <= limit) Theme.Draw(g, "창을 키우면 " + steps.Length + "단계까지 보여요", Theme.Ui(8.5f), Theme.Muted, new Rectangle(x, y, w, S(16)), Theme.L);
                    break;
                }
                Theme.Draw(g, steps[i], Theme.Ui(8.5f), Theme.Text, new Rectangle(x, y, w, hs[i]), Theme.Wrap);
                y += hs[i] + S(4);
            }
            Theme.Draw(g, hint, Theme.Ui(8.5f), wantQos ? Theme.Warn : line != null ? Theme.Ok : Theme.Muted, new Rectangle(x, r.Bottom - S(14) - hintH, w, hintH), Theme.Wrap);
        }
    }
}
