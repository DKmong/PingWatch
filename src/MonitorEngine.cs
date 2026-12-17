using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PingWatch
{
    // 1초마다 공유기 / 통신사 첫 구간 / 외부 서버에 동시에 핑을 보내고,
    // 외부가 전부 튀는 순간 어느 구간부터 지연이 생겼는지와 그 순간의 PC 상태를 기록한다.
    // 작업 스레드 하나에서 돌고, UI는 Sync 잠금 아래에서 스냅샷만 읽는다.
    sealed class MonitorEngine
    {
        const int WarmupSamples = 10;     // 기준값이 잡히기 전에는 튐 판정 안 함
        const int ProbeSamples = 20;      // 이만큼 보냈는데 한 번도 응답이 없으면 '핑에 응답하지 않는 서버'
        const int BaseWindow = 120;       // 최근 이만큼의 중앙값을 '평소'로 본다
        const int EventEndQuiet = 3;      // 정상 샘플이 연속 이만큼 나오면 한 번의 튐이 끝난 것
        const int HistoryCap = 600;       // 그래프용 최근 10분 (1초 간격 기준)
        const int TimeoutMs = 1000;
        const double HeavyUpKBs = 300;    // 게임 자체는 수십 KB/s
        const double HeavyDownKBs = 2048;
        const double CpuBusyPct = 90;
        const int ResumeGapMs = 15000;    // 샘플 사이가 간격보다 이만큼 더 벌어졌으면 PC가 자다 깬 것으로 본다
        const double ResumeQuietSec = 15; // 깬 직후 랜이 다시 붙는 동안은 튐으로 기록하지 않는다
        const string StageErrorPrefix = "오류";
        const int EventCap = 2000;        // 목록에는 최근 이만큼만 둔다 (며칠씩 켜 둬도 늘지 않게). 횟수와 합계는 따로 센다

        public const string StageChecking = "점검 중";
        public const string StagePath = "경로 확인 중";
        public const string StageWarmup = "평소값 측정 중";
        public const string StageMonitoring = "감시 중";
        public const string StagePaused = "일시정지";
        public const string StageNoNet = "연결 없음";
        public const string StageNoReply = "외부 응답 없음";

        public readonly object Sync = new object();
        public readonly Settings Cfg;
        public readonly bool IsAdmin;
        readonly double localMinMs;

        // 아래 상태는 Sync 잠금 아래에서만 읽고 쓴다.
        string stage = StageChecking;
        bool paused;
        int holds;             // 앱이 잠깐 감시를 세워 둔 횟수. 사용자의 일시정지(paused)와 따로 센다
        DateTime startTime;
        NetContext net;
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
        readonly List<SpikeEvent> events = new List<SpikeEvent>();   // 최근 EventCap개
        // 목록에서 밀려난 튐까지 포함한 이번 감시 전체의 합계 (Sync 아래)
        int eventTotal, eventSeconds;
        readonly int[] catCounts = new int[Categories.All.Length];   // Category 값이 곧 칸 번호
        readonly Tallies kindCounts = new Tallies();
        readonly Tallies suspectCounts = new Tallies();
        double upKBs, downKBs, cpu;
        bool spikingNow;
        double lastSpikeAt = double.NegativeInfinity;   // 마지막으로 튄 샘플 시각 (clock 초). 시계를 바꿔도 안 틀어지게
        readonly HistoryPoint[] ring = new HistoryPoint[HistoryCap];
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
        double doCheckedAt = double.NegativeInfinity;   // 전송 최적화를 마지막으로 확인한 때 (clock 초, Sync 아래)
        bool logFailNoted;                          // 기록 실패를 점검 결과에 이미 알렸는지 (작업 스레드만)
        bool crashLogged;                           // 감시 중 예외를 파일에 이미 남겼는지 (작업 스레드만)
        int v6Seen;                                 // IPv4 연결이 IPv6 전용으로 보인 횟수 (작업 스레드만)
        string doActive;                            // 그때의 결과 (Sync 아래)
        SpikeEvent doFor;                           // 확인 결과를 기다리는 가장 최근 튐 (Sync 아래)
        int doBusy;                                 // 확인이 돌고 있으면 1 (Interlocked로만)
        readonly double[] medianScratch = new double[BaseWindow];   // 중앙값 정렬용 (Sync 아래)
        int warnCount, warnVersion = -1;            // findingsVersion이 바뀔 때만 다시 센 경고 수 (Sync 아래)
        List<Category> topsCache = new List<Category>();   // 스냅샷끼리 같이 쓰므로 고치지 않고 통째로 바꾼다 (Sync 아래)
        int topsEvents;                             // topsCache를 만들 때의 튐 수 (Sync 아래)
        NetUsage netUsage;        // 관리자일 때만. 프로그램별 인터넷 사용량
        string netUsageNote;      // 못 잴 때 이유 (Sync 아래)
        bool powerSaving;         // 점검에서 랜카드 절전이 켜져 있었는지 (Sync 아래)
        FixInfo fixInfo = new FixInfo();   // 마지막 점검의 고칠 거리와 네트워크 정보 (Sync 아래)
        string gameModeNote;      // 게임 모드가 켜져 있으면 설명 (Sync 아래)

        public MonitorEngine(Settings cfg, bool isAdmin)
        {
            Cfg = cfg;
            IsAdmin = isAdmin;
            // 공유기/통신사 구간은 평소 몇 ms라서 외부와 같은 +40ms 기준을 쓰면
            // 랜카드 절전이나 케이블 문제로 생기는 10~40ms 흔들림을 놓치고 엉뚱하게 통신사 탓을 하게 된다.
            localMinMs = Math.Max(10, cfg.SpikeMs / 4.0);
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
            SpikeEvent open;
            lock (Sync)
            {
                open = ev;
                ev = null;
                if (open != null) open.Seconds = OpenSpikeSeconds();
            }
            try
            {
                if (open != null && open.ProcBefore != null) Complete(open);
            }
            catch { }
            try { WriteSummaryFile(); }
            catch { }
            try
            {
                if (log != null) log.Dispose();
            }
            catch { }
            foreach (Target t in targets)
            {
                try { t.Pinger.Dispose(); }
                catch { }
            }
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

        // 열려 있는 튐의 길이(초). Sync 아래에서, ev를 떼어 낼 때 부른다.
        int OpenSpikeSeconds()
        {
            return Math.Max(1, (int)Math.Round(evLastAt - evStartAt + Cfg.IntervalMs / 1000.0));
        }

        // 기록 파일에 못 쓰게 되면 점검 결과에 한 번만 알린다. 작업 스레드에서만 부른다.
        void NoteLogFailure()
        {
            if (logFailNoted || !log.Failed) return;
            logFailNoted = true;
            lock (Sync)
            {
                targetFindings.Add(new Finding(Level.Warn, "기록 파일에 쓰지 못해 이번 감시는 기록 없이 계속해요", "디스크 공간과 로그 폴더를 확인하세요"));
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
            // Loop는 멈출 때, 그리고 연결이 바뀌어 대상 목록이 달라졌을 때(새 목록으로 다시 들어온다) 정상으로 돌아온다.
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

        // 쓰지 않게 된 대상의 핑 소켓을 닫는다.
        static void DisposePingers(List<Target> list)
        {
            foreach (Target t in list)
            {
                try { t.Pinger.Dispose(); }
                catch { }
            }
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
                    extList.Add(NewTarget("ext" + extList.Count, name, a, false));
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

            int ttl;
            IPAddress hopAddr = Checks.FindIspHop(n.Gateway, extList[0].Address, () => stopRequested, out ttl);

            // Stop은 targets에 들어 있는 것만 닫는다. 그 전에 멈춘 엔진이면 여기서 만든 것을 직접 닫고 넘기지 않는다.
            bool late;
            lock (Sync)
            {
                late = stopped || stopRequested;
                if (!late)
                {
                    gw = NewTarget("gw", GatewayLabel(n), n.Gateway, true);
                    hop = hopAddr == null ? null : NewTarget("hop", "통신사", hopAddr, true);
                    hopTtl = ttl;
                    exts = extList.ToArray();
                    var all = new List<Target> { gw };
                    if (hop != null) all.Add(hop);
                    all.AddRange(exts);
                    targets = all.ToArray();
                    BuildPath();
                    stage = StageWarmup;
                }
            }
            if (late)
            {
                DisposePingers(extList);
                return false;
            }
            log.Header(targets, hop != null);
            return true;
        }

        static Target NewTarget(string key, string label, IPAddress addr, bool local)
        {
            var t = new Target();
            t.Key = key;
            t.Label = label;
            t.Address = addr;
            t.Local = local;
            t.Hist = new int[TimeoutMs + 2];   // 0 ~ TimeoutMs, 그리고 그보다 큰 값을 모으는 마지막 칸
            return t;
        }

        // 공유기 자리에 놓인 대상의 이름. 공유기 없는 연결에서는 통신사의 첫 장비이거나 이 PC 자신이다.
        static string GatewayLabel(NetContext n)
        {
            if (n.SelfGateway) return "내 PC";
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

        void Loop()
        {
            NetworkInterface nic;
            Target[] tg;
            lock (Sync)
            {
                nic = net.Nic;
                tg = targets;
            }
            IPv4InterfaceStatistics prevNet = SafeStats(nic);
            long prevIdle, prevTotal;
            Native.SystemTimes(out prevIdle, out prevTotal);
            double prevAt = clock.Elapsed.TotalSeconds;
            double lastNetCheck = prevAt;
            var tasks = new Task<PingReply>[tg.Length];
            var rtts = new double[tg.Length];
            DateTime prevWall = DateTime.MinValue;   // 직전 샘플의 실제 시각. 절전 중에는 이것만 건너뛴다
            double quietUntil = 0;                   // 이때(clock 초)까지는 튐으로 보지 않는다

            while (!stopRequested)
            {
                bool isPaused;
                lock (Sync) isPaused = paused || holds > 0;
                if (isPaused)
                {
                    wake.WaitOne();
                    prevNet = SafeStats(nic);
                    Native.SystemTimes(out prevIdle, out prevTotal);
                    prevAt = clock.Elapsed.TotalSeconds;
                    prevWall = DateTime.MinValue;   // 오래 세워 둔 것을 절전으로 착각하지 않게
                    continue;
                }

                long tickStart = clock.ElapsedMilliseconds;
                for (int i = 0; i < tg.Length; i++)
                {
                    try { tasks[i] = tg[i].Pinger.SendPingAsync(tg[i].Address, TimeoutMs); }
                    catch { tasks[i] = null; }
                }
                foreach (Task<PingReply> t in tasks)
                {
                    if (t == null) continue;
                    try { t.Wait(TimeoutMs + 1000); }
                    catch { }
                }
                for (int i = 0; i < tg.Length; i++)
                {
                    Task<PingReply> t = tasks[i];
                    rtts[i] = t != null && t.Status == TaskStatus.RanToCompletion && t.Result.Status == IPStatus.Success
                        ? t.Result.RoundtripTime
                        : double.NaN;
                }

                // PC가 자다 깨면 그 사이에 보낸 핑과 깬 직후 몇 초의 핑이 전부 손실로 나온다. 회선 문제가 아니므로 튐으로 남기지 않는다.
                DateTime wall = DateTime.UtcNow;
                if (prevWall != DateTime.MinValue && (wall - prevWall).TotalMilliseconds > Cfg.IntervalMs + ResumeGapMs)
                    quietUntil = clock.Elapsed.TotalSeconds + ResumeQuietSec;
                prevWall = wall;

                DateTime now = DateTime.Now;
                IPv4InterfaceStatistics st = SafeStats(nic);
                long idle, total;
                Native.SystemTimes(out idle, out total);
                double at = clock.Elapsed.TotalSeconds;
                double dt = Math.Max(0.001, at - prevAt);
                double up = 0, down = 0;
                long nicErr = 0;
                if (st != null && prevNet != null)
                {
                    up = Math.Max(0, (st.BytesSent - prevNet.BytesSent) / 1024.0 / dt);
                    down = Math.Max(0, (st.BytesReceived - prevNet.BytesReceived) / 1024.0 / dt);
                    nicErr = Math.Max(0, (st.IncomingPacketsWithErrors + st.OutgoingPacketsWithErrors) -
                                         (prevNet.IncomingPacketsWithErrors + prevNet.OutgoingPacketsWithErrors));
                }
                double cpuNow = total - prevTotal > 0 ? Math.Max(0, 100.0 * (1 - (double)(idle - prevIdle) / (total - prevTotal))) : 0;
                prevNet = st;
                prevIdle = idle;
                prevTotal = total;
                prevAt = at;

                SpikeEvent opened = null, takeTop = null, finished = null;
                bool spikeNow;
                lock (Sync)
                {
                    for (int i = 0; i < tg.Length; i++) UpdateTarget(tg[i], rtts[i]);
                    UpdateNoReply();
                    bool anyActive, extLost;
                    spikeNow = ExternalSpike(out extLost, out anyActive);
                    if (at < quietUntil) spikeNow = false;
                    if (!paused && holds == 0)
                        stage = anyActive ? StageMonitoring : AllNoReply() ? StageNoReply : StageWarmup;
                    spikingNow = spikeNow;
                    upKBs = up;
                    downKBs = down;
                    cpu = cpuNow;

                    if (spikeNow)
                    {
                        lastSpikeAt = at;
                        if (ev == null)
                        {
                            ev = new SpikeEvent();
                            ev.Start = now;
                            evStartAt = at;
                            // 판단 근거로 보여 줄 '튐 직전 평소값'. Median은 이번 샘플을 넣기 전 값이다.
                            foreach (Target t in tg) ev.BaseAt[t.Key] = t.Median;
                            ev.GameMode = gameModeNote;
                            opened = ev;
                        }
                        ev.Samples++;
                        ev.Quiet = 0;
                        ev.Last = now;
                        evLastAt = at;
                        Category c = GetCategory();
                        int count;
                        ev.Cats.TryGetValue(c, out count);
                        ev.Cats[c] = count + 1;
                        if (extLost) ev.Loss++;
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
                    else if (ev != null)
                    {
                        ev.Quiet++;
                        if (ev.Quiet >= EventEndQuiet)
                        {
                            finished = ev;
                            ev = null;
                            finished.Seconds = OpenSpikeSeconds();
                        }
                    }

                    var hp = new HistoryPoint();
                    hp.Time = now;
                    hp.Spike = spikeNow;
                    hp.Rtt = new float[tg.Length];
                    for (int i = 0; i < tg.Length; i++) hp.Rtt[i] = (float)tg[i].Rtt;
                    ring[ringNext] = hp;
                    ringNext = (ringNext + 1) % HistoryCap;
                    if (ringCount < HistoryCap) ringCount++;
                }

                if (opened != null)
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
                        doFresh = clock.Elapsed.TotalSeconds - doCheckedAt < 60;
                        if (doFresh) opened.DoActive = doActive;
                        else doFor = opened;
                    }
                    if (!doFresh) QueueDoCheck(opened);
                }
                if (takeTop != null) TakeTop(takeTop);
                if (finished != null) Complete(finished);
                log.Sample(now, gw, hop, exts, up, down, cpuNow, spikeNow);
                NoteLogFailure();

                if (at - lastNetCheck >= 30)
                {
                    lastNetCheck = at;
                    bool relist;
                    NetworkInterface changed = CheckNetChange(out relist);
                    // 대상 수가 달라졌으면 여기서 쓰던 목록과 배열은 더 못 쓴다. Run이 새 목록으로 다시 들어온다.
                    if (relist) return;
                    if (changed != null)
                    {
                        nic = changed;
                        prevNet = SafeStats(nic);
                    }
                    prevWall = DateTime.UtcNow;   // 경로를 다시 찾느라 걸린 시간은 절전이 아니다
                }

                int wait = Cfg.IntervalMs - (int)(clock.ElapsedMilliseconds - tickStart);
                if (wait > 0) wake.WaitOne(wait);
            }
        }

        // 공유기가 바뀌었으면(랜선 교체, 다른 와이파이 등) 대상을 새 경로로 옮긴다.
        // relist: 통신사 구간이 생기거나 없어져 대상 목록이 달라졌다.
        NetworkInterface CheckNetChange(out bool relist)
        {
            relist = false;
            NetContext cur;
            lock (Sync) cur = net;
            NetContext n = Checks.FindNet(cur);
            // IPv4가 잠깐 끊긴 사이에는 IPv6 전용처럼 보인다. 두 번 이어서(약 1분) 그렇게 보일 때만 옮겨 간다.
            if (n != null && n.V6 && !cur.V6)
            {
                if (++v6Seen < 2) return null;
            }
            else v6Seen = 0;
            if (n == null || (n.IfIndex == cur.IfIndex && n.Gateway.Equals(cur.Gateway) &&
                n.Direct == cur.Direct && n.SelfGateway == cur.SelfGateway && n.V6 == cur.V6)) return null;
            bool kindChanged = n.Direct != cur.Direct || n.SelfGateway != cur.SelfGateway || n.V6 != cur.V6;
            if (n.V6 != cur.V6)
            {
                // IPv4와 IPv6 사이를 오갔으면 외부 기준도 그쪽 주소로 옮긴다. 주소를 못 찾은 것은 그대로 둔다.
                var moved = new IPAddress[exts.Length];
                for (int i = 0; i < exts.Length; i++) moved[i] = Checks.Resolve(exts[i].Label, n.V6);
                lock (Sync)
                {
                    for (int i = 0; i < exts.Length; i++)
                    {
                        if (moved[i] == null) continue;
                        exts[i].Address = moved[i];
                        exts[i].Base.Clear();
                    }
                }
            }
            // 통신사 구간은 새 연결과 같은 종류(IPv4/IPv6)의 주소를 가진 외부 기준으로 찾는다.
            IPAddress dest = exts[0].Address;
            for (int i = 0; i < exts.Length; i++)
            {
                if (exts[i].Address.AddressFamily != n.Gateway.AddressFamily) continue;
                dest = exts[i].Address;
                break;
            }
            int ttl;
            IPAddress newHop = Checks.FindIspHop(n.Gateway, dest, () => stopRequested, out ttl);
            Target dropped = null;
            lock (Sync)
            {
                SetNet(n);
                gw.Address = n.Gateway;
                gw.Label = GatewayLabel(n);
                gw.Base.Clear();
                if (newHop != null && hop != null)
                {
                    hop.Address = newHop;
                    hop.Base.Clear();
                    hopTtl = ttl;
                }
                else if (newHop != null)
                {
                    // 이미 멈춘 엔진이면 만들지 않는다. Stop이 닫고 지나간 뒤라 핑 소켓이 남는다.
                    if (!stopped)
                    {
                        hop = NewTarget("hop", "통신사", newHop, true);
                        hopTtl = ttl;
                        relist = true;
                    }
                }
                else if (hop != null && n.V6 != cur.V6)
                {
                    // 주소 종류(IPv4/IPv6)가 다른 예전 통신사 구간은 새 연결에서 응답할 수 없다.
                    dropped = hop;
                    hop = null;
                    relist = true;
                }
                if (relist)
                {
                    var all = new List<Target> { gw };
                    if (hop != null) all.Add(hop);
                    all.AddRange(exts);
                    targets = all.ToArray();
                    // 그래프 기록은 대상 순서대로 값을 담고 있어서, 남겨 두면 예전 값이 다른 대상의 선으로 그려진다.
                    ringNext = 0;
                    ringCount = 0;
                }
                BuildPath();
            }
            if (dropped != null)
            {
                try { dropped.Pinger.Dispose(); }
                catch { }
            }
            // 연결 종류가 바뀌었으면 (공유기 있음·없음, IPv4·IPv6) 점검 결과와 공유기 정보도 새로 읽는다.
            if (kindChanged) Recheck(null);
            return n.Nic;
        }

        static IPv4InterfaceStatistics SafeStats(NetworkInterface nic)
        {
            try { return nic.GetIPv4Statistics(); }
            catch { return null; }
        }

        // 이번 샘플이 '튐'인지. 게임에 영향을 주는 건 외부까지의 지연이라, 외부가 전부 +SpikeMs 이상 튀었을 때만 기록한다.
        // 외부를 여러 곳 두는 건 서버 한 곳이 핑을 후순위로 처리해서 생기는 가짜 튐을 거르기 위해서.
        // 판정은 기준값이 잡힌 외부 서버로만 한다: 핑을 막아 둔 서버(게임 서버가 흔히 그렇다)가 섞여 있어도
        // 그 서버가 영원히 '튐 아님'으로 남아 전체 판정을 막지 않게 하기 위해서.
        bool ExternalSpike(out bool extLost, out bool anyActive)
        {
            anyActive = false;
            bool allLost = true, allSpike = true;
            for (int i = 0; i < exts.Length; i++)
            {
                Target t = exts[i];
                if (t.Base.Count < WarmupSamples) continue;
                anyActive = true;
                if (!double.IsNaN(t.Rtt)) allLost = false;
                if (!t.Spike) allSpike = false;
            }
            extLost = anyActive && allLost;
            return anyActive && allSpike;
        }

        bool AllNoReply()
        {
            for (int i = 0; i < exts.Length; i++)
            {
                if (!exts[i].NoReply) return false;
            }
            return true;
        }

        // 한 번도 응답하지 않은 외부 서버를 점검 결과에 알린다. 나중에 한 번이라도 응답하면 다시 판정에 들어간다.
        void UpdateNoReply()
        {
            foreach (Target t in exts)
            {
                bool none = t.Replies == 0 && t.Sent >= ProbeSamples;
                if (none == t.NoReply) continue;
                t.NoReply = none;
                if (none)
                {
                    t.NoReplyFinding = new Finding(Level.Warn, "외부 기준 '" + t.Label + "'은(는) 핑에 응답하지 않아서 판정에서 뺐어요",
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

        void UpdateTarget(Target t, double rtt)
        {
            t.Sent++;
            t.Rtt = rtt;
            t.Spike = false;
            t.Excess = double.NaN;
            if (t.Base.Count > 0) t.Median = Median(t.Base);
            if (t.Base.Count >= WarmupSamples)
            {
                double delta = t.Local ? Math.Max(localMinMs, 3 * t.Median) : Cfg.SpikeMs;
                t.Excess = double.IsNaN(rtt) ? double.PositiveInfinity : rtt - t.Median;
                t.Spike = t.Excess > delta;
            }
            if (double.IsNaN(rtt))
            {
                t.Lost++;
                return;
            }
            if (t.Replies == 0 || rtt > t.MaxRtt) t.MaxRtt = rtt;
            t.Replies++;
            int bucket = (int)rtt;
            if (bucket < 0) bucket = 0;
            if (bucket >= t.Hist.Length) bucket = t.Hist.Length - 1;
            t.Hist[bucket]++;
            // 튄 값도 넣는다: 중앙값이라 짧은 튐엔 안 흔들리고, 지연이 아예 바뀌면 2분쯤 뒤 새 평소값을 따라간다.
            t.Base.Add(rtt);
            if (t.Base.Count > BaseWindow) t.Base.RemoveAt(0);
        }

        // Sync 아래에서만 부른다 (정렬 자리를 같이 쓴다). list는 BaseWindow개를 넘지 않는다.
        double Median(List<double> list)
        {
            int n = list.Count;
            list.CopyTo(0, medianScratch, 0, n);
            Array.Sort(medianScratch, 0, n);
            return medianScratch[n / 2];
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

        // 외부가 튄 샘플에서 지연이 어느 구간부터 생겼는지 고른다.
        // 앞 구간에서 생긴 지연은 뒤 구간에 그대로 얹히므로, 외부 증가분의 절반 이상을 이미 보여주는
        // 가장 앞 구간을 원인으로 본다. 공유기가 우연히 10ms 흔들린 걸 외부 +150ms의 원인으로 몰지 않기 위해서.
        // 공유기/통신사 핑 손실은 외부도 같이 끊겼을 때만 인정한다: 장비가 자기 앞 핑을 버리는 건 흔하다.
        Category GetCategory()
        {
            double extExcess = double.PositiveInfinity;
            foreach (Target t in exts) if (t.Excess < extExcess) extExcess = t.Excess;
            bool extLost = double.IsPositiveInfinity(extExcess);
            double need = extLost ? 0 : 0.5 * extExcess;
            Target[] chain = { gw, hop };
            Category[] cats = { Category.Local, Category.Line };
            for (int i = 0; i < chain.Length; i++)
            {
                Target t = chain[i];
                if (t == null) return Category.Remote;
                if (double.IsPositiveInfinity(t.Excess) && !extLost) continue;
                if (t.Spike && t.Excess >= need) return cats[i];
            }
            return Category.Beyond;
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
                if (cpuName != null) e.TopCpuPct = topCpu[0].Value[0];
                if (upName != null) e.TopUpRate = topUp[0].Value[2];
                if (downName != null) e.TopDownRate = topDown[0].Value[3];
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
                Explain(e);
                e.ProcBefore = null;
                e.NetBefore = null;
                events.Add(e);
                if (events.Count > EventCap) events.RemoveAt(0);
                eventTotal++;
                eventSeconds += e.Seconds;
                catCounts[(int)e.Cat]++;
                kindCounts.Add(e.Kind);
                suspectCounts.Add(e.Suspect);
            }
            log.Event(e);
            WriteSummaryFile();
        }

        // 한 줄 이유(Headline)와 펼쳤을 때 보여 줄 근거(Facts)를 만든다. Sync 아래에서 부른다.
        // 우선순위: 랜카드 오류 > CPU 과부하 > 이 PC 트래픽 > 윈도우 업데이트 > 지연이 생긴 구간.
        // 이 PC 트래픽은 지연이 집 안이나 집 회선에서 생겼을 때만 원인으로 본다. 이 PC가 회선을 채워서 늦어졌다면
        // 통신사 첫 구간 핑도 같이 늘었어야 하므로, '통신사 너머'로 판정된 튐의 원인으로는 보지 않는다.
        void Explain(SpikeEvent e)
        {
            bool wireless = net != null && net.Wireless;
            bool direct = net != null && net.Direct;   // 공유기 없는 연결: 공유기를 만지라는 안내를 하지 않는다
            bool home = e.Cat != Category.Beyond;
            string action = Categories.Advice(e.Cat, wireless);
            if (e.NicErr > 0)
            {
                e.Kind = SpikeKinds.NicError;
                e.Headline = "랜카드 오류 패킷 " + e.NicErr + "개 · 케이블/랜카드 의심";
                action = direct
                    ? "랜 케이블을 바꿔 보세요. 그래도 계속되면 랜카드(또는 USB 랜 어댑터) 불량이에요."
                    : "랜 케이블을 바꾸고 공유기의 다른 포트에 꽂아 보세요. 그래도 계속되면 랜카드(또는 USB 랜 어댑터) 불량이에요.";
            }
            else if (e.MaxCpu >= CpuBusyPct)
            {
                e.Kind = SpikeKinds.Cpu;
                e.Suspect = e.TopCpuName ?? "";
                e.Headline = "CPU " + e.MaxCpu.ToString("0") + "% 과부하" + (e.Suspect.Length > 0 ? " · 주로 " + e.Suspect : "");
                action = e.Suspect.Length > 0
                    ? "게임 중에는 " + e.Suspect + "을(를) 끄거나, 그 작업이 끝난 뒤에 게임하세요."
                    : "게임 중에는 무거운 프로그램을 끄세요.";
            }
            else if (home && (e.MaxUp >= HeavyUpKBs || e.MaxDown >= HeavyDownKBs))
            {
                bool up = e.MaxUp / HeavyUpKBs >= e.MaxDown / HeavyDownKBs;   // 기준보다 더 많이 넘친 쪽
                string dir = up ? "업로드" : "다운로드";
                e.Kind = up ? SpikeKinds.Upload : SpikeKinds.Download;
                e.Suspect = (up ? e.TopUpName : e.TopDownName) ?? "";
                e.Headline = "이 PC " + dir + " " + Fmt.Rate(up ? e.MaxUp : e.MaxDown) + (e.Suspect.Length > 0 ? " · 주로 " + e.Suspect : "");
                action = e.Suspect.Length > 0
                    ? "게임 중에는 " + e.Suspect + "의 " + dir + "를 멈추세요."
                    : "게임 중에는 클라우드 동기화, 다운로드, 방송 송출을 멈추세요." +
                      (e.NetMeasured ? "" : " 관리자 권한으로 실행하면 어떤 프로그램인지 보여요.");
            }
            else if (home && !string.IsNullOrEmpty(e.DoActive))
            {
                e.Kind = SpikeKinds.Update;
                e.Headline = "윈도우 업데이트 다운로드 중";
                action = "설정 > Windows 업데이트 > 고급 옵션 > 사용 시간을 게임하는 시간대로 지정하세요.";
            }
            else if (e.Cat == Category.Local)
            {
                e.Kind = wireless ? SpikeKinds.Wifi : SpikeKinds.Local;
                // 목록에서는 구간 칩이 '어디서'를 이미 말해 주므로, 한 줄 이유는 '왜/무엇을 의심'만 짧게.
                e.Headline = wireless ? "와이파이 구간 · 유선 연결 권장"
                    : powerSaving ? "랜카드 절전 켜짐 · 먼저 끄세요"
                    : direct ? "랜카드·케이블·모뎀·회선 의심" : "랜카드·케이블·공유기 의심";
                if (!wireless && powerSaving)
                    action = direct
                        ? "먼저 점검 결과에 나온 랜카드 절전 기능을 끄세요. 그래도 튀면 랜 케이블을 바꾸고 모뎀을 재부팅해 보세요."
                        : "먼저 점검 결과에 나온 랜카드 절전 기능을 끄세요. 그래도 튀면 랜 케이블과 공유기 포트를 바꾸고 공유기를 재부팅해 보세요.";
            }
            else if (home)
            {
                e.Kind = SpikeKinds.Home;
                e.Headline = direct ? "이 PC는 조용함 · 통신사 쪽" : "이 PC는 조용함 · 다른 기기나 통신사 쪽";
            }
            else
            {
                e.Kind = SpikeKinds.Beyond;
                e.Headline = "집 밖 경로 문제 · 집에서는 못 고쳐요";
            }

            e.Facts.Clear();
            e.Facts.Add(new[] { "판단", Categories.Why(e.Cat) });
            e.Facts.Add(new[] { "핑 (평소→최대)", PingChange(e) });
            if (e.Cats.Count > 1)
            {
                // 한 번의 튐 안에서도 초마다 원인 구간이 다를 수 있어 숨기지 않고 보여준다.
                e.Facts.Add(new[] { "초별 구간", string.Join(", ",
                    e.Cats.OrderByDescending(kv => kv.Value).Select(kv => Categories.Short(kv.Key) + " " + kv.Value + "회")) });
            }
            if (e.Loss > 0) e.Facts.Add(new[] { "외부 무응답", e.Loss + "초 동안 외부 서버 응답이 아예 없었어요" });
            e.Facts.Add(new[] { "이 PC 전체", "업로드 " + Fmt.Rate(e.MaxUp) + " · 다운로드 " + Fmt.Rate(e.MaxDown) + " · CPU " + e.MaxCpu.ToString("0") + "%" });
            e.Facts.Add(new[] { "인터넷 쓴 프로그램", !e.NetMeasured
                ? "알 수 없어요 · " + (netUsageNote ?? "측정 준비 중이었어요")
                : e.TopNet.Count > 0 ? string.Join(", ", e.TopNet) : "눈에 띄게 쓴 프로그램이 없었어요" });
            e.Facts.Add(new[] { "CPU 쓴 프로그램", e.TopCpu.Count > 0 ? string.Join(", ", e.TopCpu) : "5% 넘게 쓴 프로그램이 없었어요" });
            if (e.TopDisk.Count > 0)
                e.Facts.Add(new[] { "디스크 쓴 프로그램", string.Join(", ", e.TopDisk) + " (참고용, 핑과 직접 관련은 적어요)" });
            if (!string.IsNullOrEmpty(e.DoActive)) e.Facts.Add(new[] { "윈도우 업데이트", "내려받는 중 (" + e.DoActive + ")" });
            if (e.NicErr > 0) e.Facts.Add(new[] { "랜카드 오류", e.NicErr + "개" });
            // 게임 모드가 켜진 채로 튀었다면 그 제한으로는 못 막은 튐이라는 뜻이라 같이 보여 준다.
            if (e.GameMode != null) e.Facts.Add(new[] { "게임 모드", e.GameMode });
            e.Facts.Add(new[] { "조치", action });
        }

        string PingChange(SpikeEvent e)
        {
            var parts = new List<string>();
            foreach (Target t in targets)
            {
                double m, b;
                if (!e.BaseAt.TryGetValue(t.Key, out b)) b = double.NaN;
                string v = t.NoReply ? "응답 없음"
                    : !e.Max.TryGetValue(t.Key, out m) ? "손실"
                    : (double.IsNaN(b) ? "" : Math.Round(b).ToString("0") + "→") + Fmt.Ms(m);
                parts.Add(t.Label + " " + v);
            }
            return string.Join(" · ", parts);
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
                    v.Median = t.Median;
                    v.LossPct = t.Sent > 0 ? 100.0 * t.Lost / t.Sent : 0;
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
                    topsEvents = eventTotal;
                }
                s.Tops = topsCache;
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

        public HistoryPoint[] CopyHistory()
        {
            lock (Sync)
            {
                var a = new HistoryPoint[ringCount];
                int start = (ringNext - ringCount + HistoryCap) % HistoryCap;
                for (int i = 0; i < ringCount; i++) a[i] = ring[(start + i) % HistoryCap];
                return a;
            }
        }

        public SpikeEvent[] CopyEvents()
        {
            lock (Sync) return events.ToArray();
        }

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
                sb.AppendLine("유력 원인: " + string.Join(" / ", s.Tops.Select(k => Categories.Name(k))));
                foreach (Category c in s.Tops) sb.AppendLine("조치: " + Categories.Advice(c, s.Wireless));
            }
            log.Summary(sb.ToString());
        }

        public static string LevelName(Level l)
        {
            return l == Level.Warn ? "경고" : l == Level.Ok ? "정상" : "정보";
        }
    }
}
