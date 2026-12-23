using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PingWatch
{
    // 트레이 아이콘이 본체. 창은 필요할 때만 보여 주고, 게임 중에는 알림(풍선, 팝업)을 절대 띄우지 않는다.
    // 알림은 둘뿐: 게임이 꺼져 있을 때 '게임 전 점검'에서 고칠 설정이 새로 보이면 풍선으로 알린다 (앱을 한 번 켜 둔 동안 같은 항목은 한 번만).
    // 관리자 권한으로 켜져 있으면 그 설정과 설치된 게임 등록을 앱이 알아서 하고, 무엇을 했는지 풍선으로 한 번 알린다 (역시 게임이 꺼져 있을 때만).
    // 상태는 트레이 아이콘 색으로만 표시: 파랑 준비, 초록 안정, 노랑 최근 5분 내 튐, 빨강 지금 튐, 회색 멈춤.
    sealed class TrayApp : ApplicationContext
    {
        public Settings Cfg;
        public MonitorEngine Engine;
        public readonly bool IsAdmin;
        public bool Exiting;
        public readonly GameMode Game = new GameMode();
        public readonly StutterWatch Stutter;
        public readonly HistoryStore History = new HistoryStore(HistoryStore.DefaultPath);   // 감시를 다시 시작해도 이어지는 10분 단위 기록
        int ticks;

        readonly MainForm form;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ToolStripMenuItem pauseItem;
        readonly ToolStripMenuItem gameItem;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly EventWaitHandle showSignal;
        IntPtr iconHandle = IntPtr.Zero;
        int iconState = -1;
        readonly HashSet<string> notifiedKinds = new HashSet<string>();   // 이미 풍선으로 알린 게임 전 점검 항목
        bool quietRecheck, quietAgain;
        // 툴팁은 내용이 바뀌었거나 포인터가 아이콘 위에 있을 때만 셸에 다시 보낸다.
        int tipState = -1, tipEvents = -1, tipHotAt;
        string tipWord;
        bool tipHot;
        // 자동 설정 (관리자 권한일 때, 앱을 켜 둔 동안 한 번). 전부 UI 스레드에서만 읽고 쓴다.
        static readonly string[] AutoKinds = { "mouse", "wingamemode", "gamebar", "do", "adapter" };   // 랜카드는 인터넷이 끊기므로 마지막
        int autoScan;                       // 0 시작 전, 1 게임 찾는 중, 2 끝남, 3 끝난 뒤 게임 모드 틱이 한 번 더 지남
        bool autoStarted, autoBusy, autoFinished;
        // 랜카드 재시작은 연결을 거의 안 쓰고 있을 때만 한다: 등록하지 않은 게임이나 통화가 연결을 쓰고 있을 수 있다.
        const double AutoIdleKBs = 5;       // 올리기+내려받기가 이보다 적으면 안 쓰는 것으로 본다
        const int AutoQuietTicks = 5;       // 이만큼 연달아 조용해야 한다 (약 10초)
        const int AutoWaitTicks = 60;       // 이만큼 기다려도 안 되면 이번 실행에서는 랜카드를 건너뛴다 (약 2분)
        int autoQuiet, autoWaits;
        int manualFixes;                    // 진행 중인 '바로 고치기' 수. 자동 설정과 겹치지 않게 한다.
        string autoBalloon;                 // 게임 중이라 미뤄 둔 자동 설정 결과 풍선 (없으면 null)
        string[] autoBalloonKinds = new string[0];   // 그 풍선이 뜰 때 알린 것으로 칠 점검 항목
        List<string> autoGameNames = new List<string>();   // 자동으로 등록한 게임 (알림용)
        // 자동 게임 등록(실행 중): 맨 앞에서 쓰고 있는 프로그램이 게임인지 GameDetect로 가려서 등록한다.
        const int FgFirstCheck = 15;        // 맨 앞에 온 지 이만큼(약 30초) 지나면 처음 확인한다. 잠깐 띄운 창은 보지 않는다
        const int FgCheckEvery = 15;        // 그 뒤로 이만큼(약 30초)마다 다시. 처음에는 메뉴 화면이라 조용할 수 있다
        const int FgMaxChecks = 6;          // 프로그램마다 이만큼까지만 (약 3분). 그래도 게임으로 안 보이면 켜 둔 동안 더 보지 않는다
        int fgPid, fgHits, fgCpuAt;
        long fgCpu = -1;                    // 지금 재는 구간을 시작할 때의 누적 CPU 시간 (100ns, 모르면 -1)
        bool fgJudging;                     // 스레드 풀에서 가리는 중
        readonly Dictionary<string, int> fgChecks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);   // 실행 파일 경로 -> 확인한 횟수
        readonly int selfPid = Process.GetCurrentProcess().Id;
        readonly Dictionary<string, bool> fgGameDirs = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);   // 실행 파일 경로 -> 게임 폴더의 프로그램인가
        // 업데이트: 하루에 한 번 GitHub의 새 릴리스를 확인하고, 설치는 사용자가 누를 때만 한다. 전부 UI 스레드에서만 읽고 쓴다.
        const int UpdateFirstMs = 60 * 1000;             // 켜고 나서 처음 확인하기까지
        const int UpdateEveryMs = 24 * 60 * 60 * 1000;   // 그 뒤 확인 간격
        readonly ToolStripMenuItem updateItem;
        readonly int startedTick = Environment.TickCount;
        int updateCheckedTick;
        bool updateChecked, updateBusy;
        UpdateInfo update;                  // 찾아 둔 새 버전 (없으면 null)
        string updateNotified;              // 풍선으로 이미 알린 버전
        int balloonPage = PingWatch.MainForm.OptimizeIndex;   // 풍선을 누르면 열 화면
        public string UpdateStatus = "";    // 설정 화면에 보일 한 줄
        LineTestResult line;                // 이번 실행에서 마지막으로 한 회선 검사

        // 지금 연결된 네트워크에서 한 회선 검사 (없으면 null). 테더링이나 회사에서 잰 속도는 이 회선의 것이 아니다.
        public LineTestResult Line
        {
            get { return line != null && line.Net == Engine.NetId ? line : null; }
            set { line = value; }
        }

        // 게임이 끝난 뒤의 정리. 게임을 하는 동안에는 언제부터 언제까지 켜져 있었는지만 적어 둔다.
        const int GameEndTicks = 5;         // 게임이 모두 꺼진 지 이만큼(약 10초) 지나야 끝난 것으로 본다
        const int GameWaitTicks = 60;       // 끝나기 직전의 튐이나 손실이 가라앉기를 기다리는 한도 (약 2분)
        const double GameMinMinutes = 3;    // 이보다 짧게 켰다 끈 것은 한 판으로 보지 않는다

        sealed class GameRun
        {
            public DateTime Start, Seen;
        }

        readonly Dictionary<string, GameRun> games = new Dictionary<string, GameRun>(StringComparer.OrdinalIgnoreCase);
        int gameGone;

        public TrayApp(bool startHidden, EventWaitHandle showSignal)
        {
            this.showSignal = showSignal;
            IsAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
            Cfg = Settings.Load();
            History.Load(Settings.LogRoot, Cfg.SpikeMs);
            // 버벅임 기록은 핑 감시와 따로 돈다 (감시를 다시 시작해도 이어지게). 로그는 지금 감시의 폴더에 남긴다.
            Stutter = new StutterWatch(() => Engine != null ? Engine.LogDir : Settings.LogRoot);
            Stutter.Start();
            // ApplicationContext에 MainForm 속성이 있어서 타입 이름을 전부 적는다.
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                Theme.SetScale(PingWatch.MainForm.FitScale((int)g.DpiX, Screen.PrimaryScreen.WorkingArea));

            form = new MainForm(this);
            IntPtr handle = form.Handle;   // 창을 띄우지 않아도 BeginInvoke가 되도록 핸들을 먼저 만든다
            GC.KeepAlive(handle);

            var menu = new ContextMenuStrip();
            menu.Renderer = new DarkMenuRenderer();
            menu.ShowImageMargin = false;
            menu.Font = Theme.Ui(9.5f);
            menu.Items.Add("열기", null, delegate { ShowMain(); });
            gameItem = new ToolStripMenuItem("게임 모드 켜기", null, delegate { ToggleGameModeFromTray(); });
            menu.Items.Add(gameItem);
            pauseItem = new ToolStripMenuItem("감시 일시정지", null, delegate { TogglePause(); });
            menu.Items.Add(pauseItem);
            menu.Items.Add("로그 폴더 열기", null, delegate { OpenLogs(); });
            updateItem = new ToolStripMenuItem(UpdateActionText, null, delegate { UpdateAction(); });
            menu.Items.Add(updateItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("종료", null, delegate { ExitApp(); });
            tray.ContextMenuStrip = menu;
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowMain(); };
            tray.MouseMove += delegate
            {
                bool cold = !TipIsHot();
                tipHot = true;
                tipHotAt = Environment.TickCount;
                if (cold) RefreshNow(false);
            };
            tray.BalloonTipClicked += delegate
            {
                ShowMain();
                form.ShowPage(balloonPage);
            };

            StartEngine();
            UpdateTray(Engine.Snapshot());
            tray.Visible = true;
            // 지난번에 게임 모드가 켜진 채로 꺼졌으면 되돌린다. 관리자가 아니어도 부른다: 전원 계획은 권한 없이 되돌릴 수 있고,
            // 못 되돌린 나머지는 기록으로 남아 화면에 알린다.
            Game.Recover();

            timer.Interval = 1000;
            timer.Tick += delegate
            {
                if (++ticks % 2 == 0)
                {
                    TickGameMode();
                    TrackGame();
                    MaybeAutoSetup();
                    MaybeRegisterRunningGame();
                    // 게임이 켜졌는지 방금 확인한 직후에만 알린다 (게임 시작 직후 1~2초 사이에 풍선이 뜨지 않게).
                    MaybeNotifyGameSettings();
                    ShowAutoBalloon();
                    MaybeCheckUpdate();
                    MaybeNotifyUpdate();
                }
                RefreshNow(false);
            };
            timer.Start();

            // PC를 끌 때도 마지막 요약을 남긴다.
            SystemEvents.SessionEnded += OnSessionEnded;
            // 주사율이나 마우스 설정을 바꾸면 게임 전 점검을 다시 한다 (윈도우 설정 화면에서 직접 바꾼 경우).
            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

            if (!(startHidden || Cfg.StartInTray)) ShowMain();
            if (showSignal != null)
            {
                var t = new Thread(WaitForShowRequests);
                t.IsBackground = true;
                t.Start();
            }
        }

        void StartEngine()
        {
            Engine = new MonitorEngine(Cfg, IsAdmin, History);
            Engine.Start();
        }

        void OnSessionEnded(object sender, SessionEndedEventArgs e)
        {
            // 종료와 같은 길로 끝낸다: 되돌린 뒤에 다음 틱이 게임 모드를 다시 켜지 않게 먼저 멈추고 (Exiting, 타이머) 그다음에 되돌린다.
            // 세션 종료가 취소되어도 메뉴가 먹지 않는 채로 남지 않게 메시지 루프까지 끝낸다.
            ExitApp();
        }

        void TickGameMode()
        {
            if (Exiting) return;
            Game.Tick(Cfg, IsAdmin, OnWifi, Engine.CopyNetTotals);
            Engine.SetGameModeNote(Game.Note);
            Stutter.SetGames(Game.RunningGames, Game.Manual, Cfg.Games);
        }

        bool OnWifi()
        {
            return Engine.Snapshot().Wireless;
        }

        // 등록한 게임이 끝나면 그동안의 튐과 버벅임을 풍선으로 한 번 정리한다. 2초마다 불린다.
        // 게임 중에는 아무것도 알리지 않는 대신, 끝난 뒤에 무슨 일이 있었는지는 창을 열지 않아도 알 수 있게.
        void TrackGame()
        {
            if (Exiting) return;
            string[] running = Game.RunningGames;
            foreach (string exe in running)
            {
                GameRun g;
                if (!games.TryGetValue(exe, out g)) games[exe] = g = new GameRun { Start = DateTime.Now };
                g.Seen = DateTime.Now;
            }
            if (running.Length > 0) gameGone = 0;
            if (running.Length > 0 || games.Count == 0 || ++gameGone < GameEndTicks) return;
            // 튐과 손실은 가라앉아야 목록에 들어간다. 인터넷이 끊겨서 게임을 껐다면 바로 그 끊김이 빠지므로 조금 기다린다. 게임이 끝난 뒤에 시작된 것은 상관없다.
            EngineSnapshot s = Engine.Snapshot();
            DateTime to = games.Values.Max(r => r.Seen).AddSeconds(2);
            bool unsettled = s.OpenSince <= to;
            if (unsettled && gameGone < GameWaitTicks) return;
            var runs = games.Where(kv => (kv.Value.Seen - kv.Value.Start).TotalMinutes >= GameMinMinutes).OrderBy(kv => kv.Value.Start).ToList();
            games.Clear();
            if (!Cfg.GameReport || runs.Count == 0) return;
            DateTime from = runs[0].Value.Start;
            Func<DateTime, bool> playing = t => runs.Any(kv => t >= kv.Value.Start && t <= kv.Value.Seen.AddSeconds(2));
            // 게임을 하는 사이에 감시를 다시 시작했으면(설정 저장 등) 앞부분은 파일에만 있다.
            SpikeEvent[] spikes = HistoryPage.Collect(Engine, from, to).Where(e => playing(e.Start)).ToArray();
            string text = GameSummary(spikes, Stutter.CopyEvents().Where(e => playing(e.Start)).ToArray(), unsettled);
            if (text == null) return;   // 아무 일도 없었다
            balloonPage = spikes.Length == 0 && !unsettled ? PingWatch.MainForm.StutterIndex
                : spikes.All(e => e.Start >= s.StartTime) ? PingWatch.MainForm.EventsIndex : PingWatch.MainForm.HistoryIndex;
            tray.BalloonTipTitle = string.Join(", ", runs.Select(kv => GameScan.Title(kv.Key))) +
                " · " + Fmt.Span((to - from).TotalSeconds);
            tray.BalloonTipText = text;
            tray.BalloonTipIcon = ToolTipIcon.Info;
            tray.ShowBalloonTip(10000);
        }

        // "핑 튐 3회 (이 PC 업로드 2 · 통신사 너머 1) · 최대 214ms". 알릴 것이 없으면 null.
        // unsettled: 아직 튀고 있어서 마지막 것은 세지 못했다.
        internal static string GameSummary(SpikeEvent[] spikes, StutterEvent[] stutters, bool unsettled)
        {
            var lines = new List<string>();
            if (unsettled) lines.Add("인터넷이 지금도 불안정해요");
            SpikeEvent[] jumps = spikes.Where(e => !e.IsLoss).ToArray(), losses = spikes.Where(e => e.IsLoss).ToArray();
            if (jumps.Length > 0)
            {
                double peak = jumps.Where(e => !double.IsNaN(e.PeakExt)).Select(e => e.PeakExt).DefaultIfEmpty(double.NaN).Max();
                lines.Add("핑 튐 " + jumps.Length + "회 (" + string.Join(" · ", jumps.GroupBy(e => e.Kind).OrderByDescending(g => g.Count()).Take(3)
                    .Select(g => SpikeKinds.Show(g.Key) + " " + g.Count())) + ")" + (double.IsNaN(peak) ? "" : " · 최대 " + Fmt.Ms(peak)));
            }
            if (losses.Length > 0) lines.Add("핑 손실 구간 " + losses.Length + "번 · 최대 " + losses.Max(e => e.LossPct).ToString("0.0", Fmt.Inv) + "%");
            if (stutters.Length > 0)
                lines.Add("버벅임 " + stutters.Length + "회 (" + string.Join(" · ", stutters.GroupBy(e => e.Kind).OrderByDescending(g => g.Count()).Select(g => g.Key + " " + g.Count())) + ")");
            if (lines.Count == 0) return null;
            lines.Add("누르면 왜 그랬는지 볼 수 있어요");
            return string.Join("\n", lines);
        }

        // 게임 모드를 켜거나 끈다. 2초마다 도는 틱을 기다리지 않고 바로 반영한다.
        public void ToggleGameMode()
        {
            Game.SetManual(!Game.Manual);
            TickGameMode();
            RefreshNow(true);
        }

        // 트레이에서 켰는데 관리자가 아니면 아무 일도 안 일어난 것처럼 보이므로, 안내가 있는 최적화 화면을 띄운다.
        void ToggleGameModeFromTray()
        {
            ToggleGameMode();
            if (!Game.Manual || IsAdmin) return;
            ShowMain();
            form.ShowPage(PingWatch.MainForm.OptimizeIndex);
        }

        public bool AutoSetupBusy { get { return autoBusy; } }

        public void ApplySettings(Settings c)
        {
            if (autoBusy) throw new InvalidOperationException("자동 설정이 끝난 뒤에 다시 저장해 주세요");
            c.Save();   // 저장이 실패하면 예외로 끝나고 감시는 그대로 둔다
            Cfg = c;
            // 멈추다 실패해도 새 감시는 꼭 시작한다 (설정은 이미 저장됐다).
            try { Engine.Stop(); }
            catch { }
            StartEngine();
            iconState = -1;
            RefreshNow(true);
        }

        // 감시를 다시 시작할 필요가 없는 설정(게임 모드)만 저장한다.
        public void SaveSettingsOnly(Settings c)
        {
            c.Save();
            Cfg = c;
        }

        // 점검 항목 바로 고치기. kind는 FixItem.Kind ("adapter", "do", "gamebar", "mouse", "wingamemode").
        public void RunFix(string kind, Action<string> done)
        {
            if (autoBusy)
            {
                done("자동 설정이 고치는 중이에요. 끝나면 다시 눌러 주세요");
                return;
            }
            manualFixes++;
            FixInfo fi = Engine.CopyFixInfo();
            MonitorEngine eng = Engine;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<string> errs = ApplyFix(kind, fi, eng);
                // 고치는 사이에 설정을 저장했으면 감시가 새로 시작됐다. 화면이 보는 지금 감시에서 다시 점검한다.
                MonitorEngine cur = Engine;
                string result = errs.Count == 0 ? "고쳤어요" : "일부 실패: " + string.Join(" / ", errs.Take(2));
                int afterRan = 0;
                Action after = delegate
                {
                    if (Interlocked.Exchange(ref afterRan, 1) != 0) return;   // 한 번만
                    try { form.BeginInvoke(new Action(delegate { manualFixes--; done(result); RefreshNow(true); })); }
                    catch { }
                };
                // 스레드 풀에서 예외가 나가면 앱이 죽는다. 다시 점검하지 못해도 결과는 화면에 알린다.
                try
                {
                    // PC 설정 항목은 그것만 다시 읽는다 (랜카드 WMI 점검까지 할 필요가 없다).
                    if (kind == "gamebar" || kind == "mouse" || kind == "wingamemode") cur.RecheckPc(after);
                    else cur.Recheck(after);
                }
                catch
                {
                    after();
                }
            });
        }

        // 맨 앞의 프로그램이 게임 폴더에 있는가. 창 모드의 조용한 로비도 쓰는 중으로 보려고 랜카드 자동 재시작 전에 확인한다.
        // 열 수 없는 프로세스(안티치트가 지키는 게임이 이렇게 보인다)와 가리지 못한 경우는 게임을 하는 중으로 본다.
        bool ForegroundIsGame()
        {
            try
            {
                int pid = Native.ForegroundProcess();
                if (pid <= 4 || pid == selfPid) return false;
                string path = Native.ProcessPath(pid);
                if (path == null) return true;
                bool game;
                if (!fgGameDirs.TryGetValue(path, out game))
                {
                    game = GameDetect.GameName(path) != null;
                    fgGameDirs[path] = game;   // 디스크와 레지스트리는 프로그램마다 한 번만 읽는다
                }
                return game;
            }
            catch { return true; }
        }

        // 항목 하나를 고친다. 스레드 풀에서 부른다 (랜카드는 다시 연결될 때까지 기다려서 오래 걸린다). 실패한 내용을 돌려주고 예외는 내지 않는다.
        List<string> ApplyFix(string kind, FixInfo fi, MonitorEngine eng)
        {
            bool adapter = kind == "adapter";
            bool held = false;
            List<string> errs;
            try
            {
                // 랜카드를 재시작하는 몇 초 동안 끊긴 것을 '튐'으로 기록하지 않게 잠시 멈춘다. 사용자의 일시정지와는 따로 센다.
                if (adapter)
                {
                    eng.Hold(true);
                    held = true;
                }
                switch (kind)
                {
                    case "adapter": errs = Fixes.Adapter(fi.AdapterName, fi.PowerKeywords, fi.PowerMgmtOn); break;
                    case "gamebar": errs = Fixes.GameBarRecording(); break;
                    case "mouse": errs = Fixes.MouseAccel(); break;
                    case "wingamemode": errs = Fixes.WindowsGameMode(); break;
                    case "do": errs = Fixes.DeliveryOptimization(); break;
                    default: errs = new List<string> { "알 수 없는 항목: " + kind }; break;
                }
                if (adapter)
                {
                    // 다시 연결될 때까지. IPv6가 먼저 붙어 IPv6 전용 망처럼 보이는 동안은 더 기다린다 (정말 IPv6 전용이면 30초 뒤에 넘어간다).
                    for (int i = 0; i < 30; i++)
                    {
                        NetContext back = Checks.FindNet();
                        if (back != null && !back.V6) break;
                        Thread.Sleep(1000);
                    }
                    Thread.Sleep(3000);
                }
            }
            catch (Exception ex)
            {
                errs = new List<string> { ex.Message };
            }
            if (held)
            {
                try { eng.Hold(false); }
                catch { }
            }
            return errs;
        }

        // 관리자 권한으로 켜져 있으면 알려진 게임을 등록하고 게임 전 점검 항목을 알아서 고친다. 2초마다 불리고, 조건이 안 맞으면 다음 틱에 다시 본다.
        // 게임 중이거나 감시가 아직 준비 중이면 미룬다 (랜카드를 재시작하면 인터넷이 몇 초 끊긴다).
        void MaybeAutoSetup()
        {
            // 읽지 못한 설정으로는 아무것도 하지 않는다 (기록을 남기려고 저장하면 사용자의 설정 파일을 기본값으로 덮는다).
            if (!IsAdmin || !Cfg.AutoSetup || Cfg.LoadFailed || Exiting || autoStarted) return;
            if (autoScan == 0)
            {
                autoScan = 1;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    List<FoundGame> found;
                    try { found = GameScan.RunKnown(); }
                    catch { found = new List<FoundGame>(); }
                    try { form.BeginInvoke(new Action(delegate { AutoScanDone(found); })); }
                    catch { }
                });
                return;
            }
            if (autoScan == 1) return;
            if (autoScan == 2)
            {
                // 방금 등록한 게임이 켜져 있는지는 다음 게임 모드 틱이 지나야 안다.
                autoScan = 3;
                return;
            }
            if (Game.RunningGames.Length > 0 || Game.Manual || Game.State == GameMode.Phase.Busy || manualFixes > 0)
            {
                autoQuiet = 0;
                return;
            }
            MonitorEngine eng = Engine;
            EngineSnapshot snap = eng.Snapshot();
            string stage = snap.Stage;
            if (stage == MonitorEngine.StageChecking || stage == MonitorEngine.StagePath || stage == MonitorEngine.StageNoNet)
            {
                autoQuiet = 0;
                return;
            }
            FixInfo fi = eng.CopyFixInfo();
            if (!fi.Checked) return;

            List<FixItem> items = fi.Items();
            var todo = new List<FixItem>();
            foreach (string kind in AutoKinds)
            {
                if (Cfg.AutoSetupDone.Contains(kind, StringComparer.OrdinalIgnoreCase)) continue;
                foreach (FixItem it in items)
                {
                    if (it.Kind == kind) todo.Add(it);
                }
            }
            FixItem adapterItem = todo.FirstOrDefault(i => i.Kind == "adapter");
            if (adapterItem != null)
            {
                // 전체 화면으로 무언가 하고 있으면 조용해도 쓰는 중으로 본다 (등록하지 않은 게임의 로비나 로딩 화면).
                bool idle = (stage == MonitorEngine.StageWarmup || stage == MonitorEngine.StageMonitoring)
                    && snap.UpKBs + snap.DownKBs < AutoIdleKBs && !Native.FullScreenBusy() && !ForegroundIsGame();
                autoQuiet = idle ? autoQuiet + 1 : 0;
                if (autoQuiet < AutoQuietTicks)
                {
                    if (++autoWaits <= AutoWaitTicks) return;
                    // 계속 쓰는 중이면 랜카드는 이번에 건너뛴다. 기록하지 않으므로 다음에 켤 때 다시 본다.
                    todo.Remove(adapterItem);
                    adapterItem = null;
                }
            }

            autoStarted = true;
            var attempted = new List<FixItem>();
            if (todo.Count == 0)
            {
                AutoSetupFinish(eng, fi, attempted, todo);
                return;
            }
            // 고치기 전에 기록부터 남긴다. 랜카드 재시작은 한 번만 하도록 미리 적어 두고,
            // 설정을 쓸 수 없으면 켤 때마다 다시 고치게 되므로 아무것도 하지 않는다.
            try
            {
                Settings c = Cfg.Clone();
                if (adapterItem != null && !c.AutoSetupDone.Contains("adapter", StringComparer.OrdinalIgnoreCase))
                    c.AutoSetupDone = c.AutoSetupDone.Concat(new[] { "adapter" }).ToArray();
                SaveSettingsOnly(c);
            }
            catch
            {
                autoFinished = true;
                return;
            }
            autoBusy = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    foreach (FixItem it in todo)
                    {
                        // 고치는 사이에 게임이 켜졌거나 앱을 끄는 중이면 나머지는 다음에 켤 때로 미룬다.
                        if (Exiting || Game.RunningGames.Length > 0 || Game.Manual || Game.State == GameMode.Phase.Busy) break;
                        attempted.Add(it);
                        ApplyFix(it.Kind, fi, eng);
                    }
                }
                catch { }
                // 위에서 무슨 일이 있었든 마무리는 꼭 부른다 (안 부르면 '고치는 중'으로 남는다).
                try
                {
                    eng.Recheck(delegate
                    {
                        try
                        {
                            form.BeginInvoke(new Action(delegate
                            {
                                TickGameMode();   // 풍선을 띄워도 되는지 지금 켜진 게임으로 판단하게
                                AutoSetupFinish(eng, fi, attempted, todo);
                            }));
                        }
                        catch { }
                    });
                }
                catch { }
            });
        }

        // 등록하지 않은 게임을 하고 있으면 알아서 등록한다 (관리자 권한 + 자동 설정일 때). 2초마다 불린다.
        // 30초 넘게 계속 맨 앞에 있는 프로그램만, 약 30초 간격으로 몇 번 본다. 게임인지는 GameDetect가 확실한 근거로만 가린다
        // (게임이 아닌 것은 넣지 않는다). 여기서는 맨 앞 프로그램과 그 CPU 사용량만 따라간다.
        void MaybeRegisterRunningGame()
        {
            if (!IsAdmin || !Cfg.AutoSetup || Cfg.LoadFailed || Exiting) return;
            // 등록한 게임이 켜져 있으면 더 찾을 것이 없으니, 그 게임의 프로세스를 열어 보지 않는다.
            int pid = Game.RunningGames.Length > 0 ? 0 : Native.ForegroundProcess();
            if (pid <= 4 || pid == selfPid)
            {
                fgPid = 0;
                fgHits = 0;
                return;
            }
            if (pid != fgPid)
            {
                fgPid = pid;
                fgHits = 1;
                fgCpu = Native.ProcessCpu(pid);
                fgCpuAt = Environment.TickCount;
                return;
            }
            fgHits++;
            if (fgJudging || fgHits < FgFirstCheck || (fgHits - FgFirstCheck) % FgCheckEvery != 0) return;

            // 열어 볼 수 없는 프로세스(안티치트가 막는 게임 등)는 어느 폴더의 것인지 확인할 수 없어서 자동으로 넣지 않는다.
            string path = Native.ProcessPath(pid);
            if (path == null) return;
            int checks;
            fgChecks.TryGetValue(path, out checks);
            if (checks >= FgMaxChecks) return;
            string name = Path.GetFileNameWithoutExtension(path);   // 게임 모드가 게임을 알아보는 이름과 같은 꼴
            string exe = name + ".exe";
            // 이름에 쉼표나 세미콜론이 있으면 쉼표로 나눠 적는 설정 목록에 넣을 수 없다.
            if (name.IndexOf(',') >= 0 || name.IndexOf(';') >= 0 ||
                Cfg.Games.Contains(exe, StringComparer.OrdinalIgnoreCase) || Cfg.AutoGamesSeen.Contains(exe, StringComparer.OrdinalIgnoreCase) ||
                GameDetect.NeverGame(path, name, Cfg))
            {
                fgChecks[path] = FgMaxChecks;   // 볼 필요가 없는 프로그램
                return;
            }
            fgChecks[path] = checks + 1;

            // 지난 구간에 CPU를 얼마나 썼는지 (코어 수 단위). 다음 확인은 지금부터 다시 잰다.
            long cpu = Native.ProcessCpu(pid);
            int tick = Environment.TickCount;
            double seconds = unchecked(tick - fgCpuAt) / 1000.0;
            double cores = fgCpu >= 0 && cpu >= fgCpu && seconds > 1 ? (cpu - fgCpu) / 1e7 / seconds : -1;
            fgCpu = cpu;
            fgCpuAt = tick;
            bool d3dFullScreen = Native.D3DFullScreen();

            // 디스크와 성능 카운터를 읽으므로 UI 스레드 밖에서 가린다.
            fgJudging = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string game = GameDetect.Judge(path, pid, cores, d3dFullScreen);
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        fgJudging = false;
                        if (game != null) RegisterRunningGame(exe, game);
                    }));
                }
                catch { }
            });
        }

        // 하고 있는 게임을 게임 목록에 넣는다 (UI 스레드). 한 번 넣은 게임은 기록해 두어서, 사용자가 지우면 다시 넣지 않는다.
        void RegisterRunningGame(string exe, string name)
        {
            if (Exiting || !Cfg.AutoSetup) return;
            if (Cfg.Games.Contains(exe, StringComparer.OrdinalIgnoreCase) || Cfg.AutoGamesSeen.Contains(exe, StringComparer.OrdinalIgnoreCase)) return;
            Settings c = Cfg.Clone();
            c.Games = c.Games.Concat(new[] { exe }).ToArray();
            c.AutoGamesSeen = c.AutoGamesSeen.Concat(new[] { exe }).ToArray();
            try { SaveSettingsOnly(c); }
            catch { return; }
            form.Optimize.AddGames(new[] { exe });
            // 지금은 게임 중이라 알리지 않는다. 게임이 끝난 뒤에 ShowAutoBalloon이 한 번 알린다.
            string line = "게임 등록: " + name;
            string text = autoBalloon == null ? line : autoBalloon + "\n" + line;
            autoBalloon = text.Length > 250 ? text.Substring(0, 250) : text;
        }

        // 알려진 게임 찾기가 끝났을 때 (UI 스레드). 처음 본 게임만 게임 목록에 넣는다:
        // 한 번 본 게임은 기록해 두어서, 사용자가 목록에서 지운 게임을 다시 넣지 않는다.
        void AutoScanDone(List<FoundGame> found)
        {
            if (Exiting) return;
            // 찾는 사이에 자동 설정을 껐거나 설정을 읽지 못하게 됐으면 아무것도 넣지 않는다. 다시 켜면 처음부터 찾는다.
            if (!Cfg.AutoSetup || Cfg.LoadFailed) { autoScan = 0; return; }
            var seen = new HashSet<string>(Cfg.AutoGamesSeen, StringComparer.OrdinalIgnoreCase);
            var have = new HashSet<string>(Cfg.Games, StringComparer.OrdinalIgnoreCase);
            var newSeen = new List<string>(Cfg.AutoGamesSeen);
            var fresh = new List<string>();
            var names = new List<string>();
            foreach (FoundGame g in found)
            {
                bool added = false;
                foreach (string exe in g.Exes)
                {
                    if (!seen.Add(exe)) continue;
                    newSeen.Add(exe);
                    if (!have.Add(exe)) continue;
                    fresh.Add(exe);
                    added = true;
                }
                if (added) names.Add(g.Name);
            }
            if (newSeen.Count != Cfg.AutoGamesSeen.Length)
            {
                Settings c = Cfg.Clone();
                c.Games = c.Games.Concat(fresh).ToArray();
                c.AutoGamesSeen = newSeen.ToArray();
                bool saved = false;
                try
                {
                    SaveSettingsOnly(c);
                    saved = true;
                }
                catch { }
                if (saved)
                {
                    autoGameNames = names;
                    form.Optimize.AddGames(fresh);
                }
            }
            autoScan = 2;
        }

        // 자동 설정의 마무리 (UI 스레드). 다시 점검한 결과로 무엇이 고쳐졌는지 가리고, 다음부터 자동으로 손대지 않을 항목을 기록한 뒤 한 번 알린다.
        void AutoSetupFinish(MonitorEngine eng, FixInfo before, List<FixItem> attempted, List<FixItem> todo)
        {
            if (Exiting) return;
            autoBusy = false;
            autoFinished = true;
            FixInfo nowFi = eng.CopyFixInfo();
            List<FixItem> now = nowFi.Items();
            var still = new HashSet<string>(now.Select(i => i.Kind));
            // 다시 읽지 못한 항목은 고쳐졌다고 하지 않는다 (랜카드가 바뀌었거나 설정을 못 읽으면 목록에서 그냥 빠진다).
            if (nowFi.AdapterName != before.AdapterName || (before.PowerRead && !nowFi.PowerRead)) still.Add("adapter");
            if (!nowFi.DoRead) still.Add("do");

            // 마우스·게임 모드·게임 바는 이번 한 번만 자동으로 고친다 (그 뒤로 바뀌어 있으면 사용자가 고른 것).
            // 전송 최적화는 고쳐지지 않았을 때만 기록해서, 안 되는 것을 켤 때마다 다시 시도하지 않는다.
            // 랜카드는 인터넷이 끊기므로 결과와 상관없이 한 번만 한다: 시작할 때 미리 적어 둔 기록을, 손대지 못했을 때만 지운다.
            // 게임이 켜져서 손대지 못하고 넘긴 항목은 기록하지 않는다 (다음에 켤 때 다시 본다).
            var tried = new HashSet<string>(attempted.Select(i => i.Kind));
            var done = new List<string>(Cfg.AutoSetupDone);
            var doneSet = new HashSet<string>(done, StringComparer.OrdinalIgnoreCase);
            bool changed = false;
            foreach (string kind in new[] { "mouse", "wingamemode", "gamebar" })
            {
                bool skipped = !tried.Contains(kind) && todo.Any(i => i.Kind == kind);
                if (!skipped && doneSet.Add(kind))
                {
                    done.Add(kind);
                    changed = true;
                }
            }
            if (tried.Contains("do") && still.Contains("do") && doneSet.Add("do"))
            {
                done.Add("do");
                changed = true;
            }
            if (tried.Contains("adapter"))
            {
                if (doneSet.Add("adapter"))
                {
                    done.Add("adapter");
                    changed = true;
                }
            }
            else if (todo.Any(i => i.Kind == "adapter"))
            {
                if (done.RemoveAll(k => string.Equals(k, "adapter", StringComparison.OrdinalIgnoreCase)) > 0) changed = true;
            }
            if (changed)
            {
                Settings c = Cfg.Clone();
                c.AutoSetupDone = done.ToArray();
                try { SaveSettingsOnly(c); }
                catch { }
            }

            string fixedText = string.Join(", ", attempted.Where(i => !still.Contains(i.Kind)).Select(i => i.Title));
            string failedText = string.Join(", ", attempted.Where(i => still.Contains(i.Kind)).Select(i => i.Title));
            string gamesText = string.Join(", ", autoGameNames);
            string restText = string.Join(", ", now.Where(i => !tried.Contains(i.Kind)).Select(i => i.Title));

            if (attempted.Count > 0)
            {
                string line = "자동 설정";
                if (fixedText.Length > 0) line += " · 고침: " + fixedText;
                if (failedText.Length > 0) line += " · 실패: " + failedText;
                form.Optimize.ShowFixMessage(line, failedText.Length > 0 ? Theme.Bad : Theme.Ok);
            }
            // 앱이 한 일이 있을 때만 알린다. 남은 항목만 있으면 평소의 '고칠 설정' 알림이 맡는다.
            bool didSomething = attempted.Count > 0 || gamesText.Length > 0;
            if (didSomething)
            {
                var parts = new List<string>();
                if (fixedText.Length > 0) parts.Add("고침: " + fixedText);
                if (gamesText.Length > 0) parts.Add("게임 등록: " + gamesText);
                if (failedText.Length > 0) parts.Add("실패: " + failedText);
                if (restText.Length > 0) parts.Add("직접 확인: " + restText);
                string text = string.Join("\n", parts);
                if (text.Length > 0)
                {
                    autoBalloon = text.Length > 250 ? text.Substring(0, 250) : text;
                    autoBalloonKinds = now.Select(i => i.Kind).ToArray();
                    ShowAutoBalloon();
                }
            }
            RefreshNow(true);
        }

        // 자동 설정 결과 풍선. 게임 중(등록한 게임이 켜져 있거나 게임 모드를 켜 둠)이면 그대로 두고, 2초마다 다시 봐서 게임이 끝난 뒤에 띄운다.
        void ShowAutoBalloon()
        {
            if (autoBalloon == null || Exiting || Game.RunningGames.Length > 0 || Game.Manual) return;
            balloonPage = PingWatch.MainForm.OptimizeIndex;
            tray.BalloonTipTitle = "PingWatch가 자동으로 설정했어요";
            tray.BalloonTipText = autoBalloon;
            tray.BalloonTipIcon = ToolTipIcon.Info;
            tray.ShowBalloonTip(10000);
            // 같은 항목을 '고칠 설정' 풍선으로 한 번 더 알리지 않게.
            foreach (string kind in autoBalloonKinds) notifiedKinds.Add(kind);
            autoBalloon = null;
            autoBalloonKinds = new string[0];
        }

        public void Recheck()
        {
            Engine.Recheck(delegate
            {
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        form.Checks.RecheckDone();
                        RefreshNow(true);
                    }));
                }
                catch { }
            });
        }

        // ---------- 업데이트 ----------

        // 메뉴와 설정 화면 단추에 보일 말.
        public string UpdateActionText
        {
            get { return update != null ? "새 버전 " + update.Version + " 설치" : "업데이트 확인"; }
        }

        // 메뉴나 단추를 눌렀을 때: 찾아 둔 새 버전이 있으면 설치하고, 없으면 지금 확인한다.
        public void UpdateAction()
        {
            if (update != null) InstallUpdate();
            else CheckUpdate(true);
        }

        void MaybeCheckUpdate()
        {
            if (Exiting || updateBusy || !Cfg.UpdateCheck) return;
            int now = Environment.TickCount;
            // TickCount는 49일마다 한 바퀴 돌아서 넘침 검사 없이 뺀다.
            int waited = updateChecked ? unchecked(now - updateCheckedTick) : unchecked(now - startedTick);
            if (waited < (updateChecked ? UpdateEveryMs : UpdateFirstMs)) return;
            CheckUpdate(false);
        }

        // manual: 사용자가 눌러서 확인한 것이면 결과를 풍선으로 알린다. 자동 확인은 새 버전이 있을 때만 알린다.
        void CheckUpdate(bool manual)
        {
            if (Exiting || updateBusy) return;
            updateBusy = true;
            updateChecked = true;
            updateCheckedTick = Environment.TickCount;
            if (manual) UpdateStatus = "새 버전을 확인하는 중이에요";
            ThreadPool.QueueUserWorkItem(delegate
            {
                UpdateInfo found = null;
                string error = null;
                try
                {
                    Updater.CleanupLeftovers();
                    found = Updater.Check();
                }
                catch (Exception ex) { error = ex.Message; }
                try { form.BeginInvoke(new Action(delegate { UpdateChecked(found, error, manual); })); }
                catch { }   // 종료 중
            });
        }

        void UpdateChecked(UpdateInfo found, string error, bool manual)
        {
            updateBusy = false;
            if (Exiting) return;
            if (error != null)
            {
                UpdateStatus = "업데이트 확인 실패: " + error;
                if (manual) ShowUpdateBalloon("업데이트를 확인하지 못했어요", error, ToolTipIcon.Warning);
                return;
            }
            update = found;
            updateItem.Text = UpdateActionText;
            if (found == null)
            {
                UpdateStatus = "최신 버전이에요 (" + DateTime.Now.ToString("HH:mm") + " 확인)";
                if (manual) ShowUpdateBalloon("PingWatch " + AppVersion.Text, "최신 버전이에요", ToolTipIcon.Info);
                return;
            }
            UpdateStatus = "새 버전 " + found.Version + "이 있어요";
            if (manual) updateNotified = null;   // 눌러서 확인했으면 이미 알린 버전이어도 다시 알린다
            MaybeNotifyUpdate();
        }

        // 새 버전 풍선은 버전마다 한 번. 게임 중(등록한 게임이 켜져 있거나 게임 모드를 켜 둠)이면 끝난 뒤로 미룬다.
        void MaybeNotifyUpdate()
        {
            if (update == null || Exiting || updateNotified == update.Version) return;
            if (Game.RunningGames.Length > 0 || Game.Manual) return;
            updateNotified = update.Version;
            ShowUpdateBalloon("PingWatch 새 버전 " + update.Version,
                "트레이 메뉴의 '" + UpdateActionText + "'를 누르면 바꾸고 다시 시작해요", ToolTipIcon.Info);
        }

        void ShowUpdateBalloon(string title, string text, ToolTipIcon icon)
        {
            balloonPage = PingWatch.MainForm.SettingsIndex;
            tray.BalloonTipTitle = title;
            tray.BalloonTipText = text.Length > 250 ? text.Substring(0, 250) : text;
            tray.BalloonTipIcon = icon;
            tray.ShowBalloonTip(10000);
        }

        void InstallUpdate()
        {
            UpdateInfo info = update;
            if (info == null || updateBusy || Exiting) return;
            ShowMain();
            string ask = "PingWatch를 " + info.Version + " 버전으로 바꾸고 다시 시작할까요?";
            if (Game.Manual) ask += "\n\n게임 모드가 꺼져요. 새 버전이 뜨면 다시 켜 주세요.";
            if (MessageBox.Show(form, ask, "PingWatch 업데이트", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            if (updateBusy || Exiting) return;   // 물어보는 동안에도 타이머는 돈다
            updateBusy = true;
            updateItem.Enabled = false;
            UpdateStatus = info.Version + " 버전을 내려받는 중이에요";
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                try { Updater.Install(info); }
                catch (Exception ex) { error = ex.Message; }
                try { form.BeginInvoke(new Action(delegate { UpdateInstalled(info, error); })); }
                catch { }   // 종료 중
            });
        }

        void UpdateInstalled(UpdateInfo info, string error)
        {
            updateBusy = false;
            updateItem.Enabled = true;
            if (Exiting) return;
            if (error != null)
            {
                UpdateStatus = "업데이트 실패: " + error;
                ShowUpdateBalloon("업데이트하지 못했어요", error, ToolTipIcon.Warning);
                return;
            }
            // 실행 파일은 이미 새것으로 바뀌었다. 새 프로세스는 이 프로세스가 끝날 때까지 기다렸다가 뜬다 (/restart).
            try
            {
                var psi = new ProcessStartInfo(Application.ExecutablePath, form.Visible ? "/restart" : "/restart /tray");
                psi.UseShellExecute = true;
                Process p = Process.Start(psi);
                if (p != null) p.Dispose();
            }
            catch (Exception ex)
            {
                // 바꾸기는 끝났으므로 다시 받지 않게 찾아 둔 버전을 지운다.
                update = null;
                updateItem.Text = UpdateActionText;
                UpdateStatus = info.Version + " 버전으로 바꿨어요. 앱을 종료하고 다시 실행해 주세요 (" + ex.Message + ")";
                return;
            }
            ExitApp();
        }

        public void RestartAsAdmin()
        {
            try
            {
                var psi = new ProcessStartInfo(Application.ExecutablePath, "/restart");
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch (Win32Exception)
            {
                return;   // UAC 창에서 '아니요'
            }
            ExitApp();
        }

        public void OpenLogs()
        {
            try
            {
                string dir = Engine.LogDir;
                Directory.CreateDirectory(dir);
                Process p = Process.Start("explorer.exe", "\"" + dir + "\"");
                if (p != null) p.Dispose();
            }
            catch { }
        }

        void TogglePause()
        {
            Engine.SetPaused(!Engine.Snapshot().Paused);
            RefreshNow(true);
        }

        public void ShowMain()
        {
            if (Exiting) return;
            if (!form.Visible) form.Show();
            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            form.Activate();
            RefreshNow(true);
        }

        // 이미 떠 있을 때 exe를 또 실행하면 두 번째 실행이 신호를 보내 이 창을 앞으로 부른다.
        void WaitForShowRequests()
        {
            while (true)
            {
                try { showSignal.WaitOne(); }
                catch { return; }
                if (Exiting) return;
                try { form.BeginInvoke(new Action(ShowMain)); }
                catch { return; }
            }
        }

        public void RefreshNow(bool force)
        {
            if (Engine == null || Exiting) return;
            EngineSnapshot s = Engine.Snapshot();
            UpdateTray(s);
            if (!form.Visible || form.WindowState == FormWindowState.Minimized) return;
            UpdateSidebar(s);
            form.UpdateView(s, force);
        }

        // 게임 전 점검에서 고칠 설정이 새로 보이면 풍선으로 한 번 알린다. 게임 중(등록한 게임이 켜져 있거나 게임 모드를 켜 둠)에는 알리지 않고
        // 게임이 끝난 뒤로 미룬다. 고친 항목은 목록에서 빠지고, 나중에 다시 생기면(예: 업데이트가 설정을 되돌림) 다시 알린다.
        void MaybeNotifyGameSettings()
        {
            if (Exiting || Game.RunningGames.Length > 0 || Game.Manual) return;
            // 자동 설정이 곧 고칠 항목을 먼저 알리지 않게, 그게 끝난 뒤에 남은 것만 알린다.
            // 설정을 읽지 못했으면 자동 설정은 돌지 않으므로 기다리지 않는다.
            if (IsAdmin && Cfg.AutoSetup && !Cfg.LoadFailed && (autoBusy || !autoFinished)) return;
            if (autoBalloon != null) return;   // 자동 설정 결과를 먼저 알린다
            FixInfo fi = Engine.CopyFixInfo();
            // 인터넷 연결까지 점검이 끝난 뒤에 한 번에 알린다 (먼저 PC 설정만, 나중에 랜카드를 따로 알리면 풍선이 두 번 뜬다).
            if (!fi.Checked || fi.NicName == null) return;
            List<FixItem> items = fi.Items();
            notifiedKinds.IntersectWith(items.Select(i => i.Kind));
            List<FixItem> fresh = items.Where(i => !notifiedKinds.Contains(i.Kind)).ToList();
            if (fresh.Count == 0) return;
            foreach (FixItem i in items) notifiedKinds.Add(i.Kind);
            string text = string.Join(" · ", items.Select(i => i.Title)) + "\n누르면 최적화 화면에서 바로 고칠 수 있어요";
            balloonPage = PingWatch.MainForm.OptimizeIndex;
            tray.BalloonTipTitle = "게임 전에 고칠 설정 " + items.Count + "개";
            tray.BalloonTipText = text.Length > 250 ? text.Substring(0, 250) : text;
            tray.BalloonTipIcon = ToolTipIcon.Info;
            tray.ShowBalloonTip(10000);
        }

        void OnDisplayChanged(object sender, EventArgs e)
        {
            // 게임이 전체 화면으로 바꾸는 것까지 매번 다시 점검하지 않게, 게임이 꺼져 있을 때만.
            if (Game.RunningGames.Length > 0 || Game.Manual) return;
            try { form.BeginInvoke(new Action(RecheckQuiet)); }
            catch { }
        }

        void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            // 마우스 프로그램이 게임별 설정으로 바꿀 때도 오므로 게임 중에는 다시 점검하지 않는다.
            if (e.Category != UserPreferenceCategory.Mouse || Game.RunningGames.Length > 0 || Game.Manual) return;
            try { form.BeginInvoke(new Action(RecheckQuiet)); }
            catch { }
        }

        // 주사율·마우스 설정이 바뀌었을 때 PC 설정 점검만 다시. 점검 중에 또 바뀌면 끝난 뒤 한 번 더 한다 (그 사이 바뀐 것을 놓치지 않게).
        void RecheckQuiet()
        {
            if (Exiting) return;
            if (quietRecheck)
            {
                quietAgain = true;
                return;
            }
            quietRecheck = true;
            quietAgain = false;
            Engine.RecheckPc(delegate
            {
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        quietRecheck = false;
                        RefreshNow(true);
                        if (quietAgain) RecheckQuiet();
                    }));
                }
                catch { }
            });
        }

        static int StateOf(EngineSnapshot s, out Color color, out string word)
        {
            if (s.Stage.StartsWith("오류", StringComparison.Ordinal)) { color = Theme.Bad; word = "오류"; return 0; }
            if (s.Paused) { color = Theme.Muted; word = "일시정지"; return 1; }
            if (s.Stage == MonitorEngine.StageNoNet) { color = Theme.Muted; word = "연결 없음"; return 2; }
            if (s.Stage == MonitorEngine.StageNoReply) { color = Theme.Muted; word = "외부 응답 없음"; return 2; }
            if (!s.Monitoring) { color = Theme.Accent; word = s.Stage; return 3; }
            if (s.SpikingNow) { color = Theme.Bad; word = "지금 튀는 중"; return 4; }
            if (s.SinceSpikeSec < 300) { color = Theme.Warn; word = "최근 5분 안에 튐"; return 5; }
            color = Theme.Ok;
            word = "안정적";
            return 6;
        }

        void UpdateSidebar(EngineSnapshot s)
        {
            Sidebar side = form.Side;
            Color c;
            string word;
            StateOf(s, out c, out word);
            side.SetStatus(c, word, "감시 " + Fmt.Duration(DateTime.Now - s.StartTime) + " · 튐 " + s.EventCount + "회");
            side.SetBadge(PingWatch.MainForm.EventsIndex, s.EventCount);
            side.SetBadge(PingWatch.MainForm.StutterIndex, Stutter.Count);
            side.SetBadge(PingWatch.MainForm.ChecksIndex, s.WarnCount);
            // 최적화: 게임 전 점검에서 고칠 항목 수 + 게임 모드를 켜지 못했거나 지난번 설정이 안 되돌려졌으면 1 (창을 열지 않아도 보이게)
            side.SetBadge(PingWatch.MainForm.OptimizeIndex, Engine.CopyFixInfo().Items().Count + (Game.State == GameMode.Phase.Failed || Game.PendingRestore ? 1 : 0));
        }

        bool TipIsHot()
        {
            if (tipHot && unchecked(Environment.TickCount - tipHotAt) >= 10000) tipHot = false;
            return tipHot;
        }

        void UpdateTray(EngineSnapshot s)
        {
            Color c;
            string word;
            int state = StateOf(s, out c, out word);
            if (state != iconState)
            {
                IntPtr oldHandle = iconHandle;
                Icon oldIcon = tray.Icon;
                tray.Icon = Icons.Tray(c, out iconHandle);
                if (oldIcon != null) oldIcon.Dispose();
                if (oldHandle != IntPtr.Zero) Native.DestroyIcon(oldHandle);
                iconState = state;
            }
            // 툴팁의 핑 값은 매초 바뀌지만 보고 있을 때만 의미가 있다. 안 보는 동안에는 상태나 튐 횟수가 바뀔 때만 다시 만든다.
            if (TipIsHot() || state != tipState || word != tipWord || s.EventCount != tipEvents)
            {
                tipState = state;
                tipWord = word;
                tipEvents = s.EventCount;
                string ext = "";
                foreach (TargetView t in s.Targets)
                {
                    if (t.Local || t.NoReply) continue;
                    ext = " · " + t.Label + " " + (t.Sent == 0 ? "-" : double.IsNaN(t.Rtt) ? "손실" : Fmt.Ms(t.Rtt));
                    break;
                }
                string text = "PingWatch · " + word + ext + " · 튐 " + s.EventCount + "회";
                tray.Text = text.Length > 63 ? text.Substring(0, 63) : text;   // 63자 넘으면 예외
            }
            pauseItem.Text = s.Paused ? "감시 다시 시작" : "감시 일시정지";
            gameItem.Text = Game.Manual ? "게임 모드 끄기" : "게임 모드 켜기";
        }

        public void ExitApp()
        {
            if (Exiting) return;
            Exiting = true;
            // 어느 단계가 실패해도 끝까지 가서 메시지 루프를 끝낸다 (중간에 멈추면 아이콘도 창도 없는 프로세스가 남아 다시 켤 수 없다).
            try { timer.Stop(); }
            catch { }
            try { SystemEvents.SessionEnded -= OnSessionEnded; }
            catch { }
            try { SystemEvents.DisplaySettingsChanged -= OnDisplayChanged; }
            catch { }
            try { SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; }
            catch { }
            try { tray.Visible = false; }
            catch { }
            try { form.Hide(); }
            catch { }
            try { Game.Shutdown(); }   // 게임 모드로 바꿔 둔 윈도우 설정을 되돌린다 (몇 초 걸릴 수 있음)
            catch { }
            try { Stutter.Dispose(); }
            catch { }
            try { Engine.Stop(); }
            catch { }
            History.Stop();
            try { tray.Dispose(); }
            catch { }
            try { if (iconHandle != IntPtr.Zero) Native.DestroyIcon(iconHandle); }
            catch { }
            try { if (showSignal != null) showSignal.Set(); }
            catch { }
            try { form.Close(); }
            catch { }
            ExitThread();
        }
    }
}
