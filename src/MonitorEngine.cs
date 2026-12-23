using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;

namespace PingWatch
{
    // 1초마다 공유기 / 통신사 첫 구간 / 외부 서버에 동시에 핑을 보내고,
    // 외부가 전부 튀는 순간 어느 구간부터 지연이 생겼는지와 그 순간의 PC 상태를 기록한다. 튀었는지는 SpikeJudge가, 원인은 Explainer가 정한다.
    // 작업 스레드 하나에서 돌고, UI는 Sync 잠금 아래에서 스냅샷만 읽는다.
    sealed class MonitorEngine
    {
        const int ProbeSamples = 20;      // 이만큼 보냈는데 한 번도 응답이 없으면 '핑에 응답하지 않는 서버'
        const double SilentProbeSec = 10; // 응답하지 않는 대상에는 이만큼에 한 번만 보낸다
        const int ChartPoints = 3600;     // 그래프용 최근 1시간 (1초에 한 점)
        const int TimeoutMs = 1000;
        const int ResumeGapMs = 15000;    // 샘플 사이가 간격보다 이만큼 더 벌어졌으면 PC가 자다 깬 것으로 본다
        const double ResumeQuietSec = 15; // 깬 직후나 다시 연결된 직후 랜이 붙는 동안은 튐으로 기록하지 않는다
        const double HoldQuietSec = 3;    // 회선 검사가 채워 둔 것이 빠질 때까지. 세워 뒀다 다시 돌릴 때 앱이 만든 튐을 기록하지 않게
        const double OfflineSec = 15;     // 랜선·와이파이가 이만큼 끊겨 있으면 튐이 아니라 '연결 없음'으로 본다
        const double RouteSaveSec = 6 * 3600;   // 평소 경로를 기록 파일에 적는 간격
        const string StageErrorPrefix = "오류";
        const int EventCap = 2000;        // 목록에는 최근 이만큼만 둔다 (며칠씩 켜 둬도 늘지 않게). 횟수와 합계는 따로 센다

        public const string StageChecking = "점검 중";
        public const string StagePath = "경로 확인 중";
        public const string StageWarmup = "평소값 측정 중";
        public const string StageMonitoring = "감시 중";
        public const string StagePaused = "일시정지";
        public const string StageNoNet = "연결 없음";
        public const string StageNoReply = "외부 응답 없음";
        public const string SelfLabel = "내 PC";   // 공유기도 통신사의 첫 장비도 답하지 않아 그 자리에 이 PC를 둔 것

        public readonly object Sync = new object();
        public readonly Settings Cfg;
        public readonly bool IsAdmin;
        readonly HistoryStore history;

        // 아래 상태는 Sync 잠금 아래에서만 읽고 쓴다.
        string stage = StageChecking;
        bool paused;
        int holds;             // 앱이 잠깐 감시를 세워 둔 횟수. 사용자의 일시정지(paused)와 따로 센다
        DateTime startTime;
        NetContext net;
        string netId = "";
        List<Finding> findings = new List<Finding>();
        List<Finding> pcFindings = new List<Finding>();   // 게임 전 점검(주사율, 마우스 등). 따로 다시 읽을 수 있게 나눠 둔다
        readonly List<Finding> targetFindings = new List<Finding>();
        DateTime checksAt;
        int findingsVersion;   // 점검 결과가 바뀔 때마다 올라간다 (화면 갱신 판단용)
        List<string[]> pathNodes = new List<string[]>();
        string pathNote = "";
        int hopTtl;
        Target gw;
        Target hop;
        Target[] exts = new Target[0];
        Target[] targets = new Target[0];
        readonly SpikeJudge judge;
        LossWatch loss;        // 연결이 바뀌면 새로 만든다 (Sync 아래)
        readonly TrafficRecord upRecord = new TrafficRecord(), downRecord = new TrafficRecord();
        readonly SlotBuilder slots = new SlotBuilder();
        readonly List<SpikeEvent> events = new List<SpikeEvent>();   // 최근 EventCap개, 시작한 순서
        // 목록에서 밀려난 튐까지 포함한 이번 감시 전체의 합계 (Sync 아래)
        int eventTotal, eventSeconds;
        readonly int[] catCounts = new int[Categories.All.Length];   // Category 값이 곧 칸 번호
        readonly Tallies kindCounts = new Tallies();
        readonly Tallies suspectCounts = new Tallies();
        double upKBs, downKBs, cpu;
        bool spikingNow;
        double lastSpikeAt = double.NegativeInfinity;   // 마지막으로 튄 샘플 시각 (clock 초). 시계를 바꿔도 안 틀어지게
        readonly HistoryPoint[] ring = new HistoryPoint[ChartPoints];
        int ringNext, ringCount;
        SpikeEvent ev;
        double evStartAt, evLastAt;   // 열려 있는 튐(ev)의 첫/마지막 튄 샘플 시각 (clock 초). 시계를 바꿔도 길이가 안 틀어지게

        SessionLog log;
        Thread worker;
        volatile bool stopRequested;
        bool stopped;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Stopwatch clock = new Stopwatch();
        readonly int selfPid = Process.GetCurrentProcess().Id;
        readonly RouteWatch route = new RouteWatch();
        double nextLearnAt;                         // 평소 경로를 다음에 재 둘 때 (clock 초, 작업 스레드만)
        double routeSavedAt = double.NegativeInfinity;   // 평소 경로를 기록 파일에 적은 때 (clock 초, Sync 아래)
        double quietUntil;                          // 이때(clock 초)까지는 튐으로 보지 않는다 (작업 스레드만)
        long linkMbps;                              // 마지막으로 본 유선 링크 속도 (작업 스레드만)
        int speedDrops;                             // 감시하는 동안 링크 속도가 떨어진 횟수 (작업 스레드만)
        Finding speedFinding;                       // 그것을 알린 점검 결과 (작업 스레드만)
        double doCheckedAt = double.NegativeInfinity;   // 전송 최적화를 마지막으로 확인한 때 (clock 초, Sync 아래)
        bool logFailNoted;                          // 기록 실패를 점검 결과에 이미 알렸는지 (작업 스레드만)
        bool crashLogged;                           // 감시 중 예외를 파일에 이미 남겼는지 (작업 스레드만)
        int v6Seen;                                 // IPv4 연결이 IPv6 전용으로 보인 횟수 (작업 스레드만)
        bool netSuspect;                            // 잠들었거나 연결이 끊겼던 적이 있어서, 주소가 같아도 다른 네트워크일 수 있다 (작업 스레드만)
        string doActive;                            // 그때의 결과 (Sync 아래)
        SpikeEvent doFor;                           // 확인 결과를 기다리는 가장 최근 튐 (Sync 아래)
        int doBusy;                                 // 확인이 돌고 있으면 1 (Interlocked로만)
        int warnCount, warnVersion = -1;            // findingsVersion이 바뀔 때만 다시 센 경고 수 (Sync 아래)
        List<Category> topsCache = new List<Category>();   // 스냅샷끼리 같이 쓰므로 고치지 않고 통째로 바꾼다 (Sync 아래)
        OwnCause ownCache;
        int topsEvents;                             // 위의 둘을 만들 때의 튐 수 (Sync 아래)
        NetUsage netUsage;        // 관리자일 때만. 프로그램별 인터넷 사용량
        string netUsageNote;      // 못 잴 때 이유 (Sync 아래)
        bool powerSaving;         // 점검에서 랜카드 절전이 켜져 있었는지 (Sync 아래)
        FixInfo fixInfo = new FixInfo();   // 마지막 점검의 고칠 거리와 네트워크 정보 (Sync 아래)
        string gameModeNote;      // 게임 모드가 켜져 있으면 설명 (Sync 아래)

        public MonitorEngine(Settings cfg, bool isAdmin, HistoryStore history)
        {
            Cfg = cfg;
            IsAdmin = isAdmin;
            this.history = history;
            judge = new SpikeJudge(cfg.SpikeMs, cfg.IntervalMs);
            loss = new LossWatch(cfg.IntervalMs);
        }

        public string LogDir { get { return log != null ? log.Dir : Settings.LogRoot; } }

        public void Start()
        {
            startTime = DateTime.Now;
            clock.Start();
            string root = Settings.LogRoot;
            log = SessionLog.Create(root, startTime);
            // 감시를 시작할 때마다 폴더가 하나씩 늘어서, 오래된 것은 여기서 지운다. 폴더가 많으면 오래 걸려서 따로 돌린다.
            int keepDays = Cfg.LogKeepDays;
            string keepDir = log.Dir;
            ThreadPool.QueueUserWorkItem(delegate { SessionLog.Prune(root, keepDays, keepDir); });
            worker = new Thread(Run);
            worker.IsBackground = true;
            worker.Name = "PingWatch monitor";
            worker.Priority = ThreadPriority.BelowNormal;
            worker.Start();
        }

        // 어느 스레드에서 불러도 된다. 마지막 요약을 남기고 로그를 닫는다.
        public void Stop()
        {
            lock (Sync)
            {
                if (stopped) return;
                stopped = true;
            }
            stopRequested = true;
            wake.Set();
            if (worker != null) worker.Join(5000);
            // 아래 단계는 하나가 실패해도 나머지를 마저 한다 (측정 세션과 핑 소켓이 남지 않게).
            try { CloseOpen(); }
            catch { }
            try
            {
                HistorySlot last;
                lock (Sync) last = Finished(slots.Take(), true);
                history.Append(last);
            }
            catch { }
            try { WriteSummaryFile(); }
            catch { }
            try
            {
                if (log != null) log.Dispose();
            }
            catch { }
            foreach (Target t in targets) DisposePinger(t);
            // 열려 있던 튐이 프로그램별 사용량을 읽은 뒤에 측정 세션(ETW)을 닫는다.
            NetUsage nu;
            lock (Sync)
            {
                nu = netUsage;
                netUsage = null;
            }
            if (nu != null)
            {
                try { nu.Dispose(); }
                catch { }
            }
        }

        public void SetPaused(bool value)
        {
            lock (Sync)
            {
                paused = value;
                if (value && !IsErrorStage(stage)) stage = StagePaused;
            }
            wake.Set();
        }

        // 사용자의 일시정지와 별개로 감시를 잠깐 세운다. 부른 횟수만큼 풀어야 다시 돈다. 어느 스레드에서 불러도 된다.
        public void Hold(bool on)
        {
            lock (Sync)
            {
                if (on)
                {
                    holds++;
                    if (!IsErrorStage(stage)) stage = StagePaused;
                }
                else if (holds > 0) holds--;
            }
            wake.Set();
        }

        // 오류 문구는 사용자가 봐야 하므로 일시정지 표시로 덮지 않는다.
        static bool IsErrorStage(string s)
        {
            return s.StartsWith(StageErrorPrefix, StringComparison.Ordinal);
        }

        // 열려 있는 튐을 떼어 낸다. 없으면 null. Sync 아래에서.
        SpikeEvent DetachSpike()
        {
            SpikeEvent open = ev;
            ev = null;
            spikingNow = false;
            if (open != null) open.Seconds = Math.Max(1, (int)Math.Round(evLastAt - evStartAt + Cfg.IntervalMs / 1000.0));
            return open;
        }

        // 열려 있던 튐과 손실 구간을 여기서 끝내고 기록한다 (멈추거나 연결이 없어졌을 때).
        void CloseOpen()
        {
            SpikeEvent open;
            LossSpan span;
            lock (Sync)
            {
                open = DetachSpike();
                judge.Close();
                span = loss.Close();
            }
            if (open != null && open.ProcBefore != null) Complete(open);
            if (span != null) CompleteLoss(span);
        }

        // 기록 파일에 못 쓰게 되면 점검 결과에 한 번만 알린다. 작업 스레드에서만 부른다.
        void NoteLogFailure()
        {
            if (logFailNoted || !log.Failed) return;
            logFailNoted = true;
            Note(new Finding(Level.Warn, "기록 파일에 쓰지 못해 이번 감시는 기록 없이 계속해요", "디스크 공간과 로그 폴더를 확인하세요"));
        }

        void Note(Finding f)
        {
            lock (Sync)
            {
                targetFindings.Add(f);
                findingsVersion++;
            }
        }

        public void Recheck(Action done)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                // 스레드 풀에서 예외가 새면 앱 전체가 꺼진다. 점검이 실패해도 done은 꼭 불러서 기다리는 쪽이 멈추지 않게.
                try
                {
                    CheckResult r = Checks.Run(IsAdmin);
                    ApplyChecks(r);
                    WriteSummaryFile();
                }
                catch { }
                finally
                {
                    if (done != null) done();
                }
            });
        }

        // 게임 전 점검의 PC 설정(주사율, 마우스, 게임 모드, 게임 바)만 다시 읽는다. 주사율·마우스 설정이 바뀌었을 때와 그 항목을 고친 뒤.
        // 랜카드·인터넷 쪽 결과는 건드리지 않아서, 인터넷이 잠깐 끊긴 순간에 불려도 그 결과가 '연결 없음'으로 덮이지 않는다.
        public void RecheckPc(Action done)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    CheckResult r = Checks.RunPc();
                    lock (Sync)
                    {
                        if (fixInfo.Checked)   // 첫 점검 전이면 그 점검이 어차피 읽는다
                        {
                            fixInfo = fixInfo.WithPc(r.Fix);
                            pcFindings = r.PcFindings;
                            findingsVersion++;
                        }
                    }
                }
                catch { }
                finally
                {
                    if (done != null) done();
                }
            });
        }

        void SetStage(string s)
        {
            lock (Sync) stage = s;
        }

        // Sync 아래에서 부른다. 튐 문구가 공유기 없는 연결인지 알 수 있게 같이 알린다.
        void SetNet(NetContext n)
        {
            net = n;
            Categories.NoRouter = n != null && n.Direct;
        }

        void ApplyChecks(CheckResult r)
        {
            lock (Sync)
            {
                findings = r.Findings;
                pcFindings = r.PcFindings;
                checksAt = DateTime.Now;
                powerSaving = r.PowerSaving;
                fixInfo = r.Fix;
                findingsVersion++;
            }
        }

        public FixInfo CopyFixInfo()
        {
            lock (Sync) return fixInfo;   // 점검할 때마다 새 객체로 바뀌고, 만든 뒤에는 고치지 않는다
        }

        public void SetGameModeNote(string note)
        {
            lock (Sync) gameModeNote = note;
        }

        // 프로그램별 [보낸, 받은] 누적 바이트. 관리자 측정(ETW)이 꺼져 있으면 null. 게임 모드 자동 제한이 쓴다.
        public Dictionary<int, long[]> CopyNetTotals()
        {
            NetUsage nu;
            lock (Sync) nu = netUsage;
            return nu != null ? nu.Snapshot() : null;
        }

        // 프로그램별 인터넷 사용량 측정(ETW)을 켠다. 안 되면 이유를 남기고 나머지 감시는 그대로 한다.
        void StartNetUsage()
        {
            string error;
            NetUsage nu = NetUsage.TryStart(IsAdmin, out error);
            bool late;
            lock (Sync)
            {
                late = stopped;
                if (!late)
                {
                    netUsage = nu;
                    netUsageNote = error;
                    if (nu != null)
                        targetFindings.Add(new Finding(Level.Ok, "프로그램별 인터넷 사용량을 재고 있어요 (튈 때 어떤 프로그램 때문인지 보여요)", null));
                    else if (IsAdmin)
                        targetFindings.Add(new Finding(Level.Info, "프로그램별 인터넷 사용량: " + error, null));
                    findingsVersion++;
                }
            }
            // 이미 멈춘 엔진이면 넘겨줄 곳이 없으니 여기서 닫는다. 닫는 데 몇 초 걸릴 수 있어서 잠금 밖에서.
            if (late && nu != null)
            {
                try { nu.Dispose(); }
                catch { }
            }
        }

        void Run()
        {
            try
            {
                SetStage(StageChecking);
                CheckResult r = RunChecks();
                ApplyChecks(r);
                lock (Sync) SetNet(r.Net);
                // 점검이 오래 걸리는 사이에 멈춘 엔진이면 여기서 끝낸다. 측정 세션은 이름이 하나라, 늦게 시작하면 새 엔진의 세션을 꺼 버린다.
                if (stopRequested) return;
                StartNetUsage();
                if (r.Net == null)
                {
                    // 연결될 때까지 가볍게 기다렸다가, 연결되면 랜카드 점검까지 다시 한다.
                    NetContext n = null;
                    while (!stopRequested && n == null)
                    {
                        SetStage(StageNoNet);
                        wake.WaitOne(5000);
                        n = Checks.FindNet();
                    }
                    if (stopRequested) return;
                    SetStage(StageChecking);
                    r = RunChecks();
                    ApplyChecks(r);
                    lock (Sync) SetNet(r.Net ?? n);
                }
                if (stopRequested || !SetupTargets()) return;
            }
            catch (Exception ex)
            {
                if (!stopRequested) SetStage("오류: " + ex.Message);
                return;
            }
            // 샘플 하나에서 예상 못 한 예외가 나도 감시는 이어 간다.
            // Loop는 멈출 때, 그리고 연결이 바뀌었을 때(새 상태로 다시 들어온다) 정상으로 돌아온다.
            while (!stopRequested)
            {
                try
                {
                    Loop();
                }
                catch (Exception ex)
                {
                    if (stopRequested) break;
                    SetStage("오류: " + ex.Message);
                    // 같은 예외가 되풀이되면 파일이 끝없이 커지므로 엔진마다 한 번만 남긴다.
                    if (!crashLogged)
                    {
                        crashLogged = true;
                        Program.LogCrash(ex);
                    }
                    wake.WaitOne(5000);
                }
            }
        }

        // 시작 점검. 연결이 막 붙을 때는 IPv6 주소가 IPv4보다 먼저 잡혀 IPv6 전용 망처럼 보일 수 있어서,
        // 그렇게 보이면 10초까지 기다려 IPv4가 붙는지 보고 다시 점검한다. 작업 스레드에서만 부른다.
        CheckResult RunChecks()
        {
            CheckResult r = Checks.Run(IsAdmin);
            if (r.Net == null || !r.Net.V6) return r;
            for (int i = 0; i < 10 && !stopRequested; i++)
            {
                wake.WaitOne(1000);
                NetContext again = Checks.FindNet();
                if (again != null && !again.V6) return Checks.Run(IsAdmin);
            }
            return r;
        }

        static void DisposePinger(Target t)
        {
            try { if (t != null && t.Pinger != null) t.Pinger.Dispose(); }
            catch { }
        }

        bool SetupTargets()
        {
            SetStage(StagePath);
            NetContext n;
            lock (Sync) n = net;
            List<Target> extList;
            List<Finding> missing;
            // 로그온 직후처럼 DNS가 아직 준비되지 않았으면 하나도 못 찾는다. 하나라도 찾을 때까지 가볍게 다시 해 본다.
            while (true)
            {
                extList = new List<Target>();
                missing = new List<Finding>();
                foreach (string name in Cfg.Targets)
                {
                    IPAddress a = Checks.Resolve(name, n.V6);
                    if (a == null)
                    {
                        missing.Add(new Finding(Level.Warn, "외부 기준 '" + name + "'의 주소를 찾지 못해 제외했어요", "설정 화면에서 주소를 확인하세요"));
                        continue;
                    }
                    extList.Add(NewTarget("ext" + extList.Count, name, a, false, 0));
                }
                if (extList.Count > 0 || stopRequested) break;
                SetStage(StageErrorPrefix + ": 외부 기준 서버를 찾지 못했어요");
                wake.WaitOne(5000);
                if (stopRequested) break;
            }
            lock (Sync)
            {
                targetFindings.AddRange(missing);
                findingsVersion++;
            }
            if (extList.Count == 0) return false;   // 멈추라는 요청으로 나온 경우
            SetStage(StagePath);

            bool direct;
            RouteHop isp = Checks.FindIspHop(n.Gateway, extList[0].Address, () => stopRequested, out direct);
            int gwTtl = stopRequested ? 0 : Checks.GatewayTtl(n, extList[0].Address);
            bool sure;
            string id = Checks.NetworkId(n, true, out sure);
            netSuspect = !sure;   // 나중에 확인되면 제대로 된 부호로 바꾼다
            history.Wait(3000);

            // Stop은 targets에 들어 있는 것만 닫는다. 그 전에 멈춘 엔진이면 여기서 만든 것을 직접 닫고 넘기지 않는다.
            bool late;
            lock (Sync)
            {
                late = stopped || stopRequested;
                if (!late)
                {
                    netId = id;
                    gw = NewTarget("gw", GatewayLabel(n), n.Gateway, true, gwTtl);
                    hop = isp == null ? null : NewTarget("hop", "통신사", isp.Address, true, direct ? 0 : isp.Ttl);
                    hopTtl = isp == null ? 0 : isp.Ttl;
                    exts = extList.ToArray();
                    ListTargets();
                    foreach (Target t in targets) SeedUsual(t);
                    ResetRoute();
                    BuildPath();
                    stage = StageWarmup;
                }
            }
            if (late)
            {
                foreach (Target t in extList) DisposePinger(t);
                return false;
            }
            log.Header(targets, hop != null);
            return true;
        }

        Target NewTarget(string key, string label, IPAddress addr, bool local, int ttl)
        {
            var t = new Target(key, label, addr, local, ttl, Cfg.IntervalMs);
            t.Pinger = new Pinger(ttl);
            return t;
        }

        // Sync 아래에서.
        void ListTargets()
        {
            var all = new List<Target> { gw };
            if (hop != null) all.Add(hop);
            all.AddRange(exts);
            targets = all.ToArray();
        }

        // 기록 파일에 적는 대상의 이름. 통신사 구간은 장비가 바뀌면 다른 값이라 주소까지 적는다.
        static string UsualKey(Target t)
        {
            return !t.Local ? t.Label : t.Key == "hop" ? "hop@" + t.Address : t.Key;
        }

        // 같은 네트워크에서 지난번에 잰 평소값으로 시작한다: 혼잡할 때 앱을 켜면 그 혼잡이 평소가 되어 버린다. Sync 아래에서.
        void SeedUsual(Target t)
        {
            double level = history.UsualOf(netId, UsualKey(t));
            t.Recent.Seed(level);
            t.Usual = level;
        }

        // 새 네트워크의 경로를 처음부터 잰다. 지난번에 적어 둔 평소 경로가 있으면 거기서 시작한다. Sync 아래에서.
        void ResetRoute()
        {
            route.Reset(exts[0].Address, history.RouteOf(netId, exts.Select(t => t.Address).ToArray()));
        }

        // 핑을 막아 두었거나 멈춘 서버까지의 경로는 끝까지 잴 수 없다. 재던 서버가 그렇게 되면 응답하는 서버로 바꾼다.
        void AimRoute()
        {
            lock (Sync)
            {
                IPAddress now = route.Dest;
                if (exts.Any(t => SpikeJudge.Answering(t) && t.Address.Equals(now))) return;
                Target other = exts.FirstOrDefault(SpikeJudge.Answering);
                if (other == null) return;
                route.Reset(other.Address, "");
                nextLearnAt = 0;   // 새 대상까지의 평소 경로를 바로 배운다
            }
        }

        // 공유기 자리에 놓인 대상의 이름. 공유기 없는 연결에서는 통신사의 첫 장비이거나 이 PC 자신이다.
        static string GatewayLabel(NetContext n)
        {
            if (n.SelfGateway) return SelfLabel;
            return n.Direct ? "첫 구간" : "공유기";
        }

        void BuildPath()
        {
            pathNodes = new List<string[]>();
            pathNodes.Add(new[] { "내 PC", net.Wireless ? "와이파이" : "유선" });
            pathNodes.Add(new[] { gw.Label, gw.Address.ToString() });
            if (hop != null) pathNodes.Add(new[] { "통신사", hop.Address + " · " + hopTtl + "번째 구간" });
            pathNodes.Add(new[] { "외부", string.Join(", ", exts.Select(t => t.Label)) });
            if (hop != null) pathNote = "";
            else if (net.Direct) pathNote = "핑에 응답하는 통신사 구간을 더 찾지 못해서 '" + gw.Label + "'·외부 두 구간으로만 나눠 봐요";
            else pathNote = "핑에 응답하는 통신사 구간을 못 찾아서 공유기와 외부 두 구간으로만 나눠 봐요";
        }

        // 대상마다 핑을 보내고 응답을 모은다. measured: 이번에 잰 대상.
        // 한 번도 응답하지 않은 대상은 드문드문 보내고 기다리지 않는다: 기다리면 매번 제한 시간(1초)을 다 써서 측정 간격이 그만큼 늘어진다.
        void Probe(Target[] tg, double[] rtts, bool[] measured)
        {
            double at = clock.Elapsed.TotalSeconds;
            IPAddress dest = exts[0].Address;
            for (int i = 0; i < tg.Length; i++)
            {
                Target t = tg[i];
                rtts[i] = double.NaN;
                measured[i] = !t.NoReply;
                if (t.NoReply)
                {
                    if (at < t.NextProbe || !t.Pinger.Take(0, out rtts[i])) continue;
                    measured[i] = !double.IsNaN(rtts[i]);   // 드디어 응답했다
                    if (measured[i]) continue;
                    t.NextProbe = at + SilentProbeSec;
                }
                t.Pinger.Send(t.Ttl > 0 ? dest : t.Address, TimeoutMs);
            }
            for (int i = 0; i < tg.Length; i++)
            {
                if (!tg[i].NoReply) tg[i].Pinger.Take(TimeoutMs + 1000, out rtts[i]);
            }
        }

        void Loop()
        {
            Target[] tg;
            int ifIndex;
            bool wired, v6;
            lock (Sync)
            {
                tg = targets;
                ifIndex = net.IfIndex;
                wired = !net.Wireless && !net.Direct;
                v6 = net.V6;
            }
            LinkStats prevLink = Native.Link(ifIndex);
            long prevIdle, prevTotal;
            Native.SystemTimes(out prevIdle, out prevTotal);
            double prevAt = clock.Elapsed.TotalSeconds;
            double lastNetCheck = prevAt;
            double downSince = double.NaN;           // 랜선·와이파이가 끊긴 것을 처음 본 때
            var rtts = new double[tg.Length];
            var measured = new bool[tg.Length];
            DateTime prevWall = DateTime.MinValue;   // 직전 샘플의 실제 시각. 절전 중에는 이것만 건너뛴다
            linkMbps = 0;

            while (!stopRequested)
            {
                bool isPaused;
                lock (Sync) isPaused = paused || holds > 0;
                if (isPaused)
                {
                    CloseOpen();   // 열어 둔 채로 멈추면 세워 둔 시간까지 튄 것으로 기록된다
                    wake.WaitOne();
                    prevLink = Native.Link(ifIndex);
                    Native.SystemTimes(out prevIdle, out prevTotal);
                    prevAt = clock.Elapsed.TotalSeconds;
                    quietUntil = Math.Max(quietUntil, prevAt + HoldQuietSec);
                    prevWall = DateTime.MinValue;   // 오래 세워 둔 것을 절전으로 착각하지 않게
                    netSuspect = true;              // 세워 둔 사이에 다른 곳으로 옮겼을 수 있다
                    lastNetCheck = double.NegativeInfinity;
                    downSince = double.NaN;
                    continue;
                }

                long tickStart = clock.ElapsedMilliseconds;
                Probe(tg, rtts, measured);

                // PC가 자다 깨면 그 사이에 보낸 핑과 깬 직후 몇 초의 핑이 전부 손실로 나온다. 회선 문제가 아니므로 튐으로 남기지 않는다.
                DateTime wall = DateTime.UtcNow;
                if (prevWall != DateTime.MinValue && (wall - prevWall).TotalMilliseconds > Cfg.IntervalMs + ResumeGapMs)
                {
                    quietUntil = clock.Elapsed.TotalSeconds + ResumeQuietSec;
                    netSuspect = true;
                    lastNetCheck = double.NegativeInfinity;   // 노트북을 들고 다른 곳에서 깨웠을 수 있다
                }
                prevWall = wall;

                DateTime now = DateTime.Now;
                LinkStats link = Native.Link(ifIndex);
                long idle, total;
                Native.SystemTimes(out idle, out total);
                double at = clock.Elapsed.TotalSeconds;
                double dt = Math.Max(0.001, at - prevAt);
                double up = 0, down = 0;
                long nicErr = 0;
                if (link.Known && prevLink.Known)
                {
                    up = Math.Max(0, (link.Sent - prevLink.Sent) / 1024.0 / dt);
                    down = Math.Max(0, (link.Received - prevLink.Received) / 1024.0 / dt);
                    nicErr = Math.Max(0, link.Errors - prevLink.Errors);
                }
                double cpuNow = total - prevTotal > 0 ? Math.Max(0, 100.0 * (1 - (double)(idle - prevIdle) / (total - prevTotal))) : 0;
                prevLink = link;
                prevIdle = idle;
                prevTotal = total;
                prevAt = at;
                bool ignore = at < quietUntil;
                // 응답이 하나라도 왔으면 연결돼 있는 것이다 (상태를 엉뚱하게 알려 주는 드라이버가 있다).
                bool linkDown = !link.Up && rtts.All(double.IsNaN);
                if (linkDown) netSuspect = true;

                SpikeEvent opened = null, takeTop = null, finished = null;
                LossSpan lossDone;
                HistorySlot slotDone;
                Verdict v;
                bool learn;
                lock (Sync)
                {
                    for (int i = 0; i < tg.Length; i++)
                    {
                        if (measured[i]) SpikeJudge.Feed(tg[i], rtts[i]);
                    }
                    UpdateNoReply();
                    bool wasOpen = judge.Open;
                    v = judge.Judge(gw, hop, exts, ignore);
                    if (!paused && holds == 0)
                        stage = v.Active ? StageMonitoring : AllNoReply() ? StageNoReply : StageWarmup;
                    spikingNow = v.Spike;
                    upKBs = up;
                    downKBs = down;
                    cpu = cpuNow;
                    bool calm = v.Active && !ignore && !judge.Open;
                    // 혼잡이 길어져 평소값까지 올라가 있으면, 튀지 않는 동안도 멀쩡한 것이 아니다. 그때를 '이만큼 올려도 멀쩡했다'고 세면
                    // 정작 원인인 사용량이 무죄가 되고, 막힌 경로를 평소 경로로 배운다.
                    bool good = calm && SpikeJudge.Lifted(exts, Cfg.SpikeMs) == 0;
                    // 튐이 가라앉는 중인 몇 초는 어느 쪽도 아니라서 세지 않는다. 통신사 너머의 튐은 이 PC의 사용량과 상관없다.
                    if (good || v.Spike)
                    {
                        bool blame = v.Spike && v.Cat != Category.Beyond;
                        upRecord.Add(at, up, blame);
                        downRecord.Add(at, down, blame);
                    }
                    lossDone = loss.Add(at, now, gw, hop, exts, !calm);

                    if (v.Spike)
                    {
                        lastSpikeAt = at;
                        if (ev == null)
                        {
                            ev = new SpikeEvent();
                            ev.Start = now;
                            evStartAt = at;
                            // 판단 근거로 보여 줄 '튐 직전 평소값'.
                            foreach (Target t in tg) ev.BaseAt[t.Key] = t.Usual;
                            ev.GameMode = gameModeNote;
                            opened = ev;
                        }
                        ev.Samples++;
                        ev.Last = now;
                        evLastAt = at;
                        int count;
                        ev.Cats.TryGetValue(v.Cat, out count);
                        ev.Cats[v.Cat] = count + 1;
                        if (v.AllLost) ev.Loss++;
                        if (linkDown) ev.LinkDown = true;
                        foreach (Target t in tg)
                        {
                            if (double.IsNaN(t.Rtt)) continue;
                            double m;
                            if (!ev.Max.TryGetValue(t.Key, out m) || t.Rtt > m) ev.Max[t.Key] = t.Rtt;
                        }
                        ev.MaxUp = Math.Max(ev.MaxUp, up);
                        ev.MaxDown = Math.Max(ev.MaxDown, down);
                        ev.MaxCpu = Math.Max(ev.MaxCpu, cpuNow);
                        ev.NicErr += nicErr;
                        // 튐 시작 다음 샘플에서 프로세스별 변화량을 잰다 (원인이 아직 진행 중일 때).
                        if (ev.Samples == 2) takeTop = ev;
                    }
                    else if (v.Ended) finished = DetachSpike();

                    slotDone = Finished(slots.Add(now, Math.Min(dt, Cfg.IntervalMs / 1000.0 + 3), exts, v, v.Spike && !wasOpen), true);
                    AddPoint(now, tg, v.Spike);
                    learn = good && !v6 && at >= nextLearnAt;
                }

                if (opened != null) BeginSpike(opened, v6);
                if (takeTop != null) TakeTop(takeTop);
                if (finished != null) Complete(finished);
                if (lossDone != null) CompleteLoss(lossDone);
                log.Sample(now, gw, hop, exts, up, down, cpuNow, v);
                history.Append(slotDone);
                NoteLogFailure();
                if (wired) NoteLinkSpeed(link, now);
                if (learn)
                {
                    AimRoute();
                    // 처음에는 몇 번 재서 평소 모습을 잡고, 그 뒤로는 가끔 새로 잰다.
                    nextLearnAt = at + (route.Learned < 3 ? 20 : 600);
                    route.Learn(() => stopRequested);
                }

                if (!linkDown) downSince = double.NaN;
                else if (double.IsNaN(downSince)) downSince = at;
                bool offline = at - downSince >= OfflineSec;
                if (offline || at - lastNetCheck >= 30)
                {
                    lastNetCheck = at;
                    // 연결이 달라졌으면 여기서 쓰던 목록과 랜카드는 더 못 쓴다. Run이 새 상태로 다시 들어온다.
                    if (CheckNetwork(offline)) return;
                    prevWall = DateTime.UtcNow;   // 연결을 다시 확인하느라 걸린 시간은 절전이 아니다
                }

                int wait = Cfg.IntervalMs - (int)(clock.ElapsedMilliseconds - tickStart);
                if (wait > 0) wake.WaitOne(wait);
            }
        }

        // 그래프에 점 하나를 더한다. 측정 간격이 1초보다 짧으면 같은 1초의 값은 한 점으로 합치고 느린 쪽을 남긴다 (튐이 가려지지 않게). Sync 아래에서.
        void AddPoint(DateTime now, Target[] tg, bool spike)
        {
            if (ringCount > 0)
            {
                int at = (ringNext + ChartPoints - 1) % ChartPoints;
                double since = (now - ring[at].Time).TotalMilliseconds;
                if (Cfg.IntervalMs < 1000 && since >= 0 && since < 1000)
                {
                    float[] r = ring[at].Rtt;
                    for (int i = 0; i < tg.Length; i++)
                    {
                        if (float.IsNaN(r[i]) || tg[i].Rtt > r[i]) r[i] = (float)tg[i].Rtt;
                    }
                    if (spike) ring[at].Spike = true;
                    return;
                }
            }
            var p = new HistoryPoint();
            p.Time = now;
            p.Spike = spike;
            p.Rtt = new float[tg.Length];
            for (int i = 0; i < tg.Length; i++) p.Rtt[i] = (float)tg[i].Rtt;
            ring[ringNext] = p;
            ringNext = (ringNext + 1) % ChartPoints;
            if (ringCount < ChartPoints) ringCount++;
        }

        // 10분 칸에 그때의 네트워크와 평소값을 적는다. saving: 파일에 적을 칸이다 (화면에 보일 복사본이 아니라). Sync 아래에서.
        HistorySlot Finished(HistorySlot s, bool saving)
        {
            if (s == null) return null;
            s.Net = netId;
            var items = targets.Where(t => t.Recent.Samples >= 60)
                .Select(t => UsualKey(t).Replace(';', ' ') + "=" + t.Recent.Measured.ToString("0", Fmt.Inv)).ToList();
            // 경로는 잘 바뀌지 않고 길어서 가끔만 적는다.
            double at = clock.Elapsed.TotalSeconds;
            if (saving && at - routeSavedAt >= RouteSaveSec && route.Learned >= 3)
            {
                routeSavedAt = at;
                items.Add(HistoryStore.RouteKey + "=" + RouteWatch.Pack(route.Usual()));
            }
            s.Usual = string.Join(";", items);
            return s;
        }

        // 튐이 막 시작됐을 때: 프로그램별 누적값을 찍어 두고, 경로와 업데이트 상태를 따로 확인한다.
        void BeginSpike(SpikeEvent opened, bool v6)
        {
            NetUsage nu;
            lock (Sync) nu = netUsage;
            // 두 스냅샷과 시각을 붙여서 잰다. 사이에 다른 일이 끼면 프로그램별 사용률이 그만큼 부풀려진다.
            Dictionary<int, ProcSample> snap = Native.SnapshotProcesses();
            Dictionary<int, long[]> netSnap = nu != null ? nu.Snapshot() : null;
            double snapAt = clock.Elapsed.TotalSeconds;
            bool doFresh;
            lock (Sync)
            {
                opened.ProcBefore = snap;
                opened.NetBefore = netSnap;
                opened.ProcBeforeAt = snapAt;
                // WMI 호출이라 1분에 한 번만.
                doFresh = snapAt - doCheckedAt < 60;
                if (doFresh) opened.DoActive = doActive;
                else doFor = opened;
            }
            if (!v6)
            {
                AimRoute();   // 재던 서버가 멈춘 것을 '회선이 끊겼다'고 적지 않게
                route.Capture(() => stopRequested, (seen, usual) =>
                {
                    double minRise = Cfg.SpikeMs / 2.0;
                    string note = RouteWatch.Describe(usual, seen, minRise);
                    if (note == null) return;
                    lock (Sync)
                    {
                        opened.RouteStart = RouteWatch.DelayStart(usual, seen, minRise);
                        opened.RouteNote = note;
                        opened.RouteText = string.Join(" · ", seen.Select(h => h.ToString()));
                    }
                });
            }
            if (!doFresh) QueueDoCheck(opened);
        }

        // 감시하는 동안 유선 링크 속도가 떨어지면 알린다. 케이블 접촉이 나쁠 때 흔한 증상인데, 시작할 때 한 번 점검해서는 놓친다.
        void NoteLinkSpeed(LinkStats link, DateTime now)
        {
            if (!link.Up || link.Mbps <= 0) return;
            if (linkMbps > 0 && link.Mbps < linkMbps)
            {
                speedDrops++;
                lock (Sync) targetFindings.Remove(speedFinding);
                speedFinding = new Finding(Level.Warn, "감시 중에 유선 링크 속도가 " + linkMbps + "→" + link.Mbps + " Mbps로 떨어졌어요 (" +
                    now.ToString("M/d HH:mm", Fmt.Inv) + (speedDrops > 1 ? ", " + speedDrops + "번째" : "") + ")",
                    "랜 케이블 접촉이 나쁠 때 흔한 증상이에요. 케이블을 다시 꽂아 보고, 반복되면 케이블이나 공유기 포트를 바꾸세요");
                Note(speedFinding);
            }
            linkMbps = link.Mbps;
        }

        // 연결이 바뀌었는지 본다 (랜선 교체, 다른 와이파이 등). 바뀌었으면 대상을 새 경로로 옮기고 true.
        // offline: 지금 쓰던 랜카드의 연결이 끊긴 채로 있다. 다른 연결도 없으면 생길 때까지 여기서 기다린다.
        bool CheckNetwork(bool offline)
        {
            NetContext cur;
            lock (Sync) cur = net;
            NetContext n = Checks.FindNet(cur);
            bool waited = false;
            if (n == null)
            {
                // 끊긴 채로 두는 것은 튐이 아니다. 몇 시간짜리 튐이 기록되지 않게 여기서 끝내고 기다린다.
                CloseOpen();
                while (n == null && !stopRequested)
                {
                    lock (Sync) stage = paused || holds > 0 ? StagePaused : StageNoNet;
                    wake.WaitOne(2000);
                    n = Checks.FindNet(cur);
                }
                if (stopRequested) return true;
                waited = true;
                quietUntil = clock.Elapsed.TotalSeconds + ResumeQuietSec;
            }
            // IPv4가 잠깐 끊긴 사이에는 IPv6 전용처럼 보인다. 두 번 이어서(약 1분) 그렇게 보일 때만 옮겨 간다.
            if (n.V6 && !cur.V6)
            {
                if (++v6Seen < 2) return waited;
            }
            else v6Seen = 0;
            if (n.IfIndex == cur.IfIndex && n.Gateway.Equals(cur.Gateway) && n.Via == cur.Via &&
                n.Direct == cur.Direct && n.SelfGateway == cur.SelfGateway && n.V6 == cur.V6 && !Elsewhere(n)) return waited || offline;
            MoveTo(n, cur);
            return true;
        }

        // 공유기의 주소는 같지만 다른 네트워크인지. 집과 카페의 공유기가 똑같이 192.168.0.1인 일은 흔해서, 끊겼거나 잠들었던 뒤에는 MAC 주소까지 본다.
        // 와이파이는 측정과 측정 사이에도 옮겨 붙을 수 있어서 늘 본다.
        bool Elsewhere(NetContext n)
        {
            if (!netSuspect && !n.Wireless) return false;
            bool sure;
            string id = Checks.NetworkId(n, netSuspect, out sure);
            if (!sure) return false;   // 아직 모른다. 다음에 다시 본다
            lock (Sync)
            {
                if (id != netId) return true;
                // 다른 곳에서 막 깨어났으면 윈도우가 앞 네트워크의 주소를 아직 기억하고 있을 수 있다. 응답이 온 뒤에야 믿는다.
                if (targets.Any(t => !double.IsNaN(t.Rtt))) netSuspect = false;
                return false;
            }
        }

        void MoveTo(NetContext n, NetContext cur)
        {
            CloseOpen();
            // 채우던 10분 칸은 여기까지가 앞 네트워크의 것이다.
            HistorySlot before;
            lock (Sync) before = Finished(slots.Take(), true);
            history.Append(before);
            bool kindChanged = n.Direct != cur.Direct || n.SelfGateway != cur.SelfGateway || n.V6 != cur.V6;
            var moved = new IPAddress[exts.Length];
            if (n.V6 != cur.V6)
            {
                // IPv4와 IPv6 사이를 오갔으면 외부 기준도 그쪽 주소로 옮긴다. 주소를 못 찾은 것은 그대로 둔다.
                for (int i = 0; i < exts.Length; i++) moved[i] = Checks.Resolve(exts[i].Label, n.V6);
            }
            // 통신사 구간은 새 연결과 같은 종류(IPv4/IPv6)의 주소를 가진 외부 기준으로 찾는다.
            IPAddress dest = exts[0].Address;
            for (int i = 0; i < exts.Length; i++)
            {
                IPAddress a = moved[i] ?? exts[i].Address;
                if (a.AddressFamily != n.Gateway.AddressFamily) continue;
                dest = a;
                break;
            }
            bool direct;
            RouteHop isp = Checks.FindIspHop(n.Gateway, dest, () => stopRequested, out direct);
            int gwTtl = stopRequested ? 0 : Checks.GatewayTtl(n, dest);
            bool sure;
            string id = Checks.NetworkId(n, true, out sure);
            netSuspect = !sure;
            var dropped = new List<Target>();
            lock (Sync)
            {
                // 이미 멈춘 엔진이면 새로 만들지 않는다. Stop이 닫고 지나간 뒤라 핑 소켓이 남는다.
                if (stopped) return;
                SetNet(n);
                netId = id;
                bool hadHop = hop != null;
                dropped.Add(gw);
                gw = NewTarget("gw", GatewayLabel(n), n.Gateway, true, gwTtl);
                if (hop != null) dropped.Add(hop);
                hop = isp == null ? null : NewTarget("hop", "통신사", isp.Address, true, direct ? 0 : isp.Ttl);
                hopTtl = isp == null ? 0 : isp.Ttl;
                for (int i = 0; i < exts.Length; i++)
                {
                    if (moved[i] != null) exts[i].Address = moved[i];
                    exts[i].Recent.Clear();   // 다른 연결의 평소값은 새 연결의 평소값이 아니다
                    exts[i].SentBefore = exts[i].Sent;   // 핑을 막아 둔 서버인지도 새 연결에서 다시 본다 (회사나 학교 망이 막기도 한다)
                    exts[i].RepliesBefore = exts[i].Replies;
                }
                foreach (Target t in dropped)
                {
                    if (t.NoReplyFinding == null) continue;
                    targetFindings.Remove(t.NoReplyFinding);
                    findingsVersion++;
                }
                loss = new LossWatch(Cfg.IntervalMs);
                ListTargets();
                foreach (Target t in targets) SeedUsual(t);
                upRecord.Clear();
                downRecord.Clear();
                if (hadHop != (hop != null))
                {
                    // 그래프 기록은 대상 순서대로 값을 담고 있어서, 남겨 두면 예전 값이 다른 대상의 선으로 그려진다.
                    ringNext = 0;
                    ringCount = 0;
                }
                ResetRoute();
                BuildPath();
            }
            nextLearnAt = 0;
            foreach (Target t in dropped) DisposePinger(t);
            // 연결 종류가 바뀌었으면 (공유기 있음·없음, IPv4·IPv6) 점검 결과와 공유기 정보도 새로 읽는다.
            if (kindChanged || n.IfIndex != cur.IfIndex) Recheck(null);
        }

        bool AllNoReply()
        {
            for (int i = 0; i < exts.Length; i++)
            {
                if (!exts[i].NoReply) return false;
            }
            return true;
        }

        // 한 번도 응답하지 않은 대상을 점검 결과에 알린다. 나중에 한 번이라도 응답하면 다시 판정에 들어간다.
        void UpdateNoReply()
        {
            foreach (Target t in targets)
            {
                bool none = !t.Replied && t.Sent - t.SentBefore >= ProbeSamples;
                if (none == t.NoReply) continue;
                t.NoReply = none;
                if (none)
                {
                    t.NoReplyFinding = t.Local
                        ? new Finding(Level.Info, t.Label + " 구간이 핑에 응답하지 않아요. 튀어도 이 구간에서 생긴 지연인지는 나눠 보지 못해요", null)
                        : new Finding(Level.Warn, "외부 기준 '" + t.Label + "'은(는) 핑에 응답하지 않아서 판정에서 뺐어요",
                            "게임 서버는 핑을 막아 두는 경우가 많아요. 설정에서 빼거나, 8.8.8.8처럼 응답하는 서버와 함께 두세요");
                    targetFindings.Add(t.NoReplyFinding);
                }
                else
                {
                    targetFindings.Remove(t.NoReplyFinding);
                    t.NoReplyFinding = null;
                }
                findingsVersion++;
            }
        }

        // 응답 시간을 작은 것부터 늘어놓았을 때 p 지점의 값 (0.5 = 중앙값). 응답이 없으면 NaN.
        static double Percentile(Target t, double p)
        {
            int n = t.Replies;
            if (n == 0) return double.NaN;
            int k = Math.Min(n - 1, (int)Math.Floor(p * n));
            int seen = 0;
            for (int i = 0; i < t.Hist.Length; i++)
            {
                seen += t.Hist[i];
                if (seen > k) return i;
            }
            return t.Hist.Length - 1;
        }

        // 윈도우 업데이트(전송 최적화)가 내려받는 중인지 스레드 풀에서 확인해 튐 기록에 채운다.
        // WMI가 수백 ms 걸릴 수 있어서, 튐이 막 시작된 순간에 핑 보내는 스레드를 세우지 않으려고 따로 돌린다.
        // 이미 돌고 있으면 그 결과가 doFor(가장 최근 튐)에도 들어간다. 결과가 오기 전에 끝난 튐은 지금처럼 '없음'으로 판정된다.
        void QueueDoCheck(SpikeEvent e)
        {
            if (Interlocked.CompareExchange(ref doBusy, 1, 0) != 0) return;
            try
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    // 스레드 풀에서 예외가 새면 앱 전체가 꺼진다.
                    string value = null;
                    try
                    {
                        value = Checks.DeliveryOptimizationDownloading();
                    }
                    catch { }
                    finally
                    {
                        lock (Sync)
                        {
                            doActive = value;
                            doCheckedAt = clock.Elapsed.TotalSeconds;
                            e.DoActive = value;
                            if (doFor != null) doFor.DoActive = value;
                            doFor = null;
                        }
                        Interlocked.Exchange(ref doBusy, 0);
                    }
                });
            }
            catch
            {
                Interlocked.Exchange(ref doBusy, 0);
            }
        }

        // 튐 시작 직후 1초 남짓 동안 프로그램별로 무엇을 얼마나 썼는지 잰다 (원인이 아직 진행 중일 때).
        // 인터넷 사용량은 ETW(관리자일 때만), CPU와 디스크는 프로세스 카운터에서.
        void TakeTop(SpikeEvent e)
        {
            Dictionary<int, ProcSample> before;
            Dictionary<int, long[]> netBefore;
            double at;
            NetUsage nu;
            lock (Sync)
            {
                before = e.ProcBefore;
                netBefore = e.NetBefore;
                at = e.ProcBeforeAt;
                nu = netUsage;
            }
            if (before == null) return;
            double seconds = Math.Max(0.2, clock.Elapsed.TotalSeconds - at);
            Dictionary<int, ProcSample> after = Native.SnapshotProcesses();
            Dictionary<int, long[]> netAfter = nu != null && netBefore != null ? nu.Snapshot() : null;
            int cores = Environment.ProcessorCount;

            // 같은 프로그램의 여러 프로세스(크롬 탭 등)는 이름으로 합친다. svchost만은 안에 든 서비스가 제각각이라 따로 둔다.
            var use = new Dictionary<string, double[]>();   // 이름 -> [CPU %, 디스크 KB/s, 업 KB/s, 다운 KB/s]
            var pidOf = new Dictionary<string, int>();      // svchost 묶음 -> pid (서비스 이름 표시용)
            Action<int, int, double> add = (pid, slot, v) =>
            {
                ProcSample s;
                string name = after.TryGetValue(pid, out s) || before.TryGetValue(pid, out s) ? s.Name : "PID " + pid;
                string key = name.Equals("svchost", StringComparison.OrdinalIgnoreCase) ? "svchost#" + pid : name;
                double[] a;
                if (!use.TryGetValue(key, out a))
                {
                    use[key] = a = new double[4];
                    pidOf[key] = pid;
                }
                a[slot] += v;
            };
            foreach (var kv in after)
            {
                ProcSample b;
                if (kv.Key == selfPid || !before.TryGetValue(kv.Key, out b)) continue;
                if (kv.Value.Cpu >= 0 && b.Cpu >= 0) add(kv.Key, 0, (kv.Value.Cpu - b.Cpu) / (seconds * 1e7 * cores) * 100);
                if (kv.Value.Io >= 0 && b.Io >= 0) add(kv.Key, 1, (kv.Value.Io - b.Io) / 1024.0 / seconds);
            }
            if (netAfter != null)
            {
                foreach (var kv in netAfter)
                {
                    if (kv.Key == selfPid) continue;
                    long[] b;
                    netBefore.TryGetValue(kv.Key, out b);
                    long sent = kv.Value[0] - (b != null ? b[0] : 0);
                    long received = kv.Value[1] - (b != null ? b[1] : 0);
                    // 두 스냅샷 사이에 오래 조용하던 프로세스의 누적이 지워졌다가 다시 쌓였으면, 새로 쌓인 만큼이 그 사이에 쓴 양이다.
                    if (sent < 0) sent = kv.Value[0];
                    if (received < 0) received = kv.Value[1];
                    add(kv.Key, 2, sent / 1024.0 / seconds);
                    add(kv.Key, 3, received / 1024.0 / seconds);
                }
            }

            var topCpu = use.Where(r => r.Value[0] >= 5).OrderByDescending(r => r.Value[0]).Take(3).ToList();
            var topDisk = use.Where(r => r.Value[1] >= 512).OrderByDescending(r => r.Value[1]).Take(3).ToList();
            var topNet = use.Where(r => r.Value[2] + r.Value[3] >= 20).OrderByDescending(r => r.Value[2] + r.Value[3]).Take(3).ToList();
            var topUp = use.Where(r => r.Value[2] >= 20).OrderByDescending(r => r.Value[2]).Take(1).ToList();
            var topDown = use.Where(r => r.Value[3] >= 20).OrderByDescending(r => r.Value[3]).Take(1).ToList();

            bool anySvc = topCpu.Concat(topDisk).Concat(topNet).Any(r => r.Key.StartsWith("svchost#", StringComparison.Ordinal));
            Dictionary<int, List<string>> svc = anySvc ? Checks.ServicesByPid() : null;
            Func<string, string> label = key => key.StartsWith("svchost#", StringComparison.Ordinal) ? ProcLabel(pidOf[key], "svchost", svc) : key;

            List<string> cpuText = topCpu.Select(r => label(r.Key) + " " + r.Value[0].ToString("0") + "%").ToList();
            List<string> diskText = topDisk.Select(r => label(r.Key) + " " + Fmt.Rate(r.Value[1])).ToList();
            List<string> netText = topNet.Select(r => label(r.Key) + " (업 " + Fmt.Rate(r.Value[2]) + " · 다운 " + Fmt.Rate(r.Value[3]) + ")").ToList();
            string cpuName = topCpu.Count > 0 ? label(topCpu[0].Key) : null;
            string upName = topUp.Count > 0 ? label(topUp[0].Key) : null;
            string downName = topDown.Count > 0 ? label(topDown[0].Key) : null;
            lock (Sync)
            {
                e.NetMeasured = netAfter != null;
                e.TopCpu = cpuText;
                e.TopDisk = diskText;
                e.TopNet = netText;
                e.TopCpuName = cpuName;
                e.TopUpName = upName;
                e.TopDownName = downName;
                e.TopTaken = true;
            }
        }

        public static string ProcLabel(int pid, string name, Dictionary<int, List<string>> svc)
        {
            List<string> list;
            if (svc != null && svc.TryGetValue(pid, out list) && list.Count > 0)
                return name + "(" + string.Join(",", list.Take(3)) + ")";
            return name;
        }

        // Sync 아래에서.
        SpikeContext Context()
        {
            return new SpikeContext
            {
                Wireless = net != null && net.Wireless,
                Direct = net != null && net.Direct,
                PowerSaving = powerSaving,
                GatewayMuted = !SpikeJudge.Measured(gw),
                NetUsageNote = netUsageNote,
                Targets = targets,
                Up = upRecord,
                Down = downRecord,
            };
        }

        void Complete(SpikeEvent e)
        {
            if (!e.TopTaken) TakeTop(e);
            lock (Sync)
            {
                Category best = Category.Beyond;
                int bestN = -1;
                foreach (Category c in Categories.All)
                {
                    int n;
                    if (e.Cats.TryGetValue(c, out n) && n > bestN)
                    {
                        best = c;
                        bestN = n;
                    }
                }
                e.Cat = best;
                foreach (Target t in exts)
                {
                    double m, b;
                    if (!e.Max.TryGetValue(t.Key, out m)) continue;
                    if (double.IsNaN(e.PeakExt) || m > e.PeakExt) e.PeakExt = m;
                    if (e.BaseAt.TryGetValue(t.Key, out b) && !double.IsNaN(b) && (double.IsNaN(e.PeakExcess) || m - b > e.PeakExcess))
                        e.PeakExcess = m - b;
                }
                Explainer.Explain(e, Context());
                e.ProcBefore = null;
                e.NetBefore = null;
                Record(e);
            }
            log.Event(e);
            WriteSummaryFile();
        }

        void CompleteLoss(LossSpan span)
        {
            SpikeEvent e;
            lock (Sync)
            {
                e = Explainer.FromLoss(span, Context());
                Record(e);
            }
            log.Event(e);
            WriteSummaryFile();
        }

        // 목록과 합계에 넣는다. 손실 구간은 끝나야 넣을 수 있어서, 그 사이에 끝난 튐보다 앞자리를 찾아 넣는다. Sync 아래에서.
        void Record(SpikeEvent e)
        {
            int at = events.Count;
            while (at > 0 && events[at - 1].Start > e.Start) at--;
            events.Insert(at, e);
            if (events.Count > EventCap) events.RemoveAt(0);
            eventTotal++;
            eventSeconds += e.Seconds;
            catCounts[(int)e.Cat]++;
            kindCounts.Add(e.Kind);
            suspectCounts.Add(e.Suspect);
        }

        // ---------- UI가 읽는 부분 ----------

        public EngineSnapshot Snapshot()
        {
            lock (Sync)
            {
                var s = new EngineSnapshot();
                s.Stage = stage;
                s.Paused = paused;
                s.Monitoring = stage == StageMonitoring;
                s.SpikingNow = spikingNow && !paused && holds == 0;
                s.Losing = loss.Open;
                s.OpenSince = ev != null ? ev.Start : DateTime.MaxValue;
                if (loss.Open && loss.Since < s.OpenSince) s.OpenSince = loss.Since;
                s.RaisedMs = SpikeJudge.Lifted(exts, Cfg.SpikeMs);
                s.Wireless = net != null && net.Wireless;
                s.StartTime = startTime;
                s.SinceSpikeSec = clock.Elapsed.TotalSeconds - lastSpikeAt;   // 튄 적이 없으면 +무한대가 된다
                s.UpKBs = upKBs;
                s.DownKBs = downKBs;
                s.Cpu = cpu;
                s.EventCount = eventTotal;
                if (warnVersion != findingsVersion)
                {
                    warnCount = CountWarn(findings) + CountWarn(pcFindings) + CountWarn(targetFindings);
                    warnVersion = findingsVersion;
                }
                s.WarnCount = warnCount;
                s.PathNodes = pathNodes;
                s.PathNote = pathNote;
                s.ChecksAt = checksAt;
                s.FindingsVersion = findingsVersion;
                s.NetUsageNote = netUsage != null ? null : netUsageNote ?? "측정을 준비하는 중이에요";
                var views = new TargetView[targets.Length];
                for (int i = 0; i < views.Length; i++)
                {
                    Target t = targets[i];
                    var v = new TargetView();
                    v.Label = t.Label;
                    v.Address = t.Address.ToString();
                    v.Rtt = t.Rtt;
                    v.Usual = t.Usual;
                    v.Jitter = t.Jitter;
                    v.LossPct = t.Recent.LossPct;
                    v.Sent = t.Sent;
                    v.Spike = t.Spike;
                    v.Local = t.Local;
                    v.NoReply = t.NoReply;
                    views[i] = v;
                }
                s.Targets = views;
                // 튐은 끝났을 때 구간이 정해진 채로 목록에 들어가고 그 뒤로 바뀌지 않아서, 수가 같으면 결과도 같다.
                if (topsEvents != eventTotal)
                {
                    topsCache = TopCategories(CountByCategory());
                    ownCache = OwnCause.Of(kindCounts.Sorted(), events);
                    topsEvents = eventTotal;
                }
                s.Tops = topsCache;
                s.Own = ownCache;
                return s;
            }
        }

        static int CountWarn(List<Finding> list)
        {
            int n = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Level == Level.Warn) n++;
            }
            return n;
        }

        // 그래프용 기록에서 최근 seconds초.
        public HistoryPoint[] CopyHistory(double seconds)
        {
            lock (Sync)
            {
                if (ringCount == 0) return new HistoryPoint[0];
                int start = (ringNext - ringCount + ChartPoints) % ChartPoints, skip = 0;
                DateTime from = ring[(ringNext + ChartPoints - 1) % ChartPoints].Time.AddSeconds(-seconds);
                while (skip < ringCount - 1 && ring[(start + skip) % ChartPoints].Time < from) skip++;
                var a = new HistoryPoint[ringCount - skip];
                for (int i = 0; i < a.Length; i++) a[i] = ring[(start + skip + i) % ChartPoints];
                return a;
            }
        }

        // 아직 파일에 적지 않은, 채우고 있는 10분 칸 (없으면 null).
        public HistorySlot CurrentSlot()
        {
            lock (Sync) return Finished(slots.Peek(), false);
        }

        // 지금 연결된 네트워크의 부호 (HistorySlot.Net과 같은 값).
        public string NetId { get { lock (Sync) return netId; } }

        // 회선 검사가 핑을 보낼 외부 서버와 그 서버의 조용할 때 핑, 지금 쓰는 랜카드. 아직 응답을 받은 서버가 없으면 false.
        public bool TestTarget(out IPAddress target, out double usual, out int ifIndex)
        {
            lock (Sync)
            {
                // 한 서버로 가는 길만 바뀌어 느려진 것을 회선이 붐비는 것으로 보지 않게, 가장 덜 느려진 서버로 잰다.
                Target t = exts.Where(SpikeJudge.Answering).OrderBy(x => double.IsNaN(SpikeJudge.Lift(x)) ? double.MaxValue : SpikeJudge.Lift(x)).FirstOrDefault();
                target = t == null ? null : t.Address;
                usual = t == null ? double.NaN : t.Recent.Floor;
                ifIndex = net == null ? 0 : net.IfIndex;
                return t != null && net != null;
            }
        }

        // 조용할 때의 경로 (보고서용). 아직 재지 못했으면 빈 배열.
        public RouteHop[] UsualRoute()
        {
            return route.Usual();
        }

        public SpikeEvent[] CopyEvents()
        {
            lock (Sync) return events.ToArray();
        }

        // 튐이 너무 많아 앞의 것이 목록에서 밀려났다. 밀려난 것은 기록 파일에만 있다.
        public bool Trimmed { get { lock (Sync) return eventTotal > events.Count; } }

        public Finding[] CopyFindings()
        {
            lock (Sync) return findings.Concat(pcFindings).Concat(targetFindings).ToArray();
        }

        public Summary BuildSummary()
        {
            lock (Sync)
            {
                var s = new Summary();
                s.Start = startTime;
                s.Elapsed = DateTime.Now - startTime;
                s.Wireless = net != null && net.Wireless;
                foreach (Target t in targets)
                {
                    var seg = new SegmentStat();
                    seg.Label = t.Label;
                    seg.Local = t.Local;
                    seg.Median = Percentile(t, 0.5);
                    seg.P95 = Percentile(t, 0.95);
                    seg.Max = t.Replies > 0 ? t.MaxRtt : double.NaN;
                    seg.LossPct = t.Sent > 0 ? 100.0 * t.Lost / t.Sent : 0;
                    s.Segments.Add(seg);
                }
                s.EventCount = eventTotal;
                s.EventSeconds = eventSeconds;
                s.ByCat = CountByCategory();
                s.Kinds = kindCounts.Sorted();
                s.Suspects = suspectCounts.Sorted();
                s.Tops = TopCategories(s.ByCat);
                s.Own = OwnCause.Of(s.Kinds, events);
                return s;
            }
        }

        // 이름별 횟수. 목록에서 밀려난 튐까지 세려고 튐이 끝날 때마다 더해 둔다. Sync 아래에서만 쓴다.
        sealed class Tallies
        {
            readonly List<string> order = new List<string>();   // 처음 나온 순서
            readonly Dictionary<string, int> counts = new Dictionary<string, int>();

            public void Add(string key)
            {
                if (string.IsNullOrEmpty(key)) return;
                int n;
                if (!counts.TryGetValue(key, out n)) order.Add(key);
                counts[key] = n + 1;
            }

            // 많은 것부터. 횟수가 같으면 먼저 나온 것이 앞 (정렬이 순서를 지킨다).
            public List<KeyValuePair<string, int>> Sorted()
            {
                return order.Select(k => new KeyValuePair<string, int>(k, counts[k]))
                    .OrderByDescending(kv => kv.Value)
                    .ToList();
            }
        }

        // 많은 것부터, 같으면 구간 순서대로. Sync 아래에서 부른다.
        List<KeyValuePair<Category, int>> CountByCategory()
        {
            var list = new List<KeyValuePair<Category, int>>();
            foreach (Category c in Categories.All)   // 구간 순서대로 넣고, 정렬이 그 순서를 지킨다
            {
                int n = catCounts[(int)c];
                if (n > 0) list.Add(new KeyValuePair<Category, int>(c, n));
            }
            return list.OrderByDescending(kv => kv.Value).ToList();
        }

        // 횟수가 같은 구간이 여럿이면 하나를 임의로 고르지 않고 모두 돌려준다.
        static List<Category> TopCategories(List<KeyValuePair<Category, int>> byCat)
        {
            if (byCat.Count == 0) return new List<Category>();
            int top = byCat[0].Value;
            return byCat.Where(kv => kv.Value == top).Select(kv => kv.Key).ToList();
        }

        void WriteSummaryFile()
        {
            if (log == null) return;
            Summary s = BuildSummary();
            Finding[] all = CopyFindings();
            var sb = new StringBuilder();
            sb.AppendLine("=== 시작 점검 ===");
            foreach (Finding f in all)
            {
                sb.AppendLine("[" + LevelName(f.Level) + "] " + f.Text);
                if (f.Fix.Length > 0) sb.AppendLine("       조치: " + f.Fix);
            }
            sb.AppendLine();
            sb.AppendLine("=== 요약 (" + s.Start.ToString("yyyy-MM-dd HH:mm") + " 부터 " + Fmt.Duration(s.Elapsed) + ") ===");
            sb.AppendLine("구간          중앙값      95%     최대    손실");
            foreach (SegmentStat seg in s.Segments)
            {
                sb.AppendLine(seg.Label.PadRight(10) + Fmt.Ms(seg.Median).PadLeft(9) + Fmt.Ms(seg.P95).PadLeft(9) +
                              Fmt.Ms(seg.Max).PadLeft(9) + (seg.LossPct.ToString("0.0", Fmt.Inv) + "%").PadLeft(8));
            }
            sb.AppendLine();
            if (s.EventCount == 0)
            {
                sb.AppendLine("핑 튐 없음. 문제가 자주 생기는 시간대에 게임을 하면서 다시 켜 두세요.");
            }
            else
            {
                sb.AppendLine("핑 튐 " + s.EventCount + "회, 총 " + s.EventSeconds + "초");
                foreach (var kv in s.ByCat) sb.AppendLine("  " + Categories.Name(kv.Key) + ": " + kv.Value + "회");
                if (s.Kinds.Count > 0)
                {
                    sb.AppendLine("자주 나온 이유:");
                    foreach (var kv in s.Kinds) sb.AppendLine("  " + SpikeKinds.Show(kv.Key) + ": " + kv.Value + "회");
                }
                if (s.Suspects.Count > 0)
                {
                    sb.AppendLine("자주 의심된 프로그램:");
                    foreach (var kv in s.Suspects) sb.AppendLine("  " + kv.Key + ": " + kv.Value + "회");
                }
                sb.AppendLine();
                sb.AppendLine("유력 원인: " + (s.Own != null ? SpikeKinds.Show(s.Own.Kind) + " (" + s.EventCount + "회 중 " + s.Own.Count + "회)"
                    : string.Join(" / ", s.Tops.Select(k => Categories.Name(k)))));
                foreach (string a in s.Own != null ? new[] { s.Own.Advice } : s.Tops.Select(c => Categories.Advice(c, s.Wireless))) sb.AppendLine("조치: " + a);
            }
            log.Summary(sb.ToString());
        }

        public static string LevelName(Level l)
        {
            return l == Level.Warn ? "경고" : l == Level.Ok ? "정상" : "정보";
        }
    }
}
