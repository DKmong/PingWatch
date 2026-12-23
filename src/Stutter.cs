using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace PingWatch
{
    // 버벅임 기록 한 건: 게임 중 CPU·메모리·디스크 중 하나라도 한계에 닿아 있던 구간.
    sealed class StutterEvent
    {
        public DateTime Start, Last;
        public int Seconds;
        public bool Cpu, Mem, Disk;              // 어느 한계에 닿았는지
        public double PeakCpu, PeakMem, PeakPagesIn;
        public double PeakDisk = double.NaN;     // NaN = 디스크를 못 잼
        public string DiskName = "";             // 가장 바빴던 디스크 (예: C:)
        public string Game;                      // 그때 켜져 있던 등록 게임 (등록 게임 없이 게임 모드만 켜 둔 때면 null)
        public string[] Running = new string[0]; // 그때 켜져 있던 등록 게임 전부
        public bool GameModeOn;                  // 그때 사용자가 게임 모드를 켜 두었는지
        public string Kind = "";                 // 목록 칩: 메모리 / CPU / 디스크 (가장 의심되는 한 가지)
        public string Headline = "";
        public string Suspect = "";              // 게임이 아닌 프로그램 중 가장 의심되는 것 (없으면 "")
        public readonly List<string[]> Facts = new List<string[]>();   // 펼쳤을 때: [제목, 내용]

        // 시작할 때 잰 프로그램별 사용량. 이름 -> [CPU %, 디스크 KB/s, 메모리 바이트]
        internal Dictionary<string, double[]> Use;
        internal Func<string, string> Label;
        internal int Quiet;
    }

    // 지금 값 (화면 표시용)
    sealed class StutterNow
    {
        public double Cpu = double.NaN, Mem = double.NaN, Disk = double.NaN;   // NaN = 아직 잰 값이 없다
        public long MemUsed, MemTotal;
        public string DiskName = "";
        public string Game;      // 기록 중인 게임 (없으면 null)
        public bool Recording;
    }

    // 게임 중에 CPU·메모리·디스크가 한계에 닿은 순간을 기록하고, 그때 어떤 프로그램이 쓰고 있었는지 남긴다.
    // 자체 스레드에서 1초마다 잰다. 핑 감시와 따로 돌아서 인터넷이 끊겨도, 설정을 바꿔 감시가 다시 시작돼도 이어진다.
    // 게임 프로세스는 PROCESS_QUERY_LIMITED_INFORMATION으로만 읽는다 (안티치트가 문제 삼지 않는 수준).
    sealed class StutterWatch : IDisposable
    {
        public const double CpuLimit = 90;        // 전체 CPU %
        public const double MemLimit = 90;        // 실제 메모리 사용 %. 이 이상이면서 디스크에서 다시 읽고 있으면 한계
        public const double MemHardLimit = 95;    // 이 이상이면 다시 읽기가 없어도 한계
        public const double PagesInLimit = 100;   // 디스크에서 메모리로 다시 읽은 쪽 수/초 (1쪽 4KB)
        public const double DiskLimit = 95;       // 디스크 바쁨 %
        const int OpenAfter = 2;                  // 연속 이만큼 닿아야 기록 (한순간 튄 것은 버벅임으로 보지 않는다)
        const int EndQuiet = 3;                   // 정상이 연속 이만큼이면 한 건이 끝난 것
        const int Cap = 300;

        readonly object gate = new object();
        readonly List<StutterEvent> events = new List<StutterEvent>();
        int added;   // 지금까지 기록한 건수 (목록은 최근 Cap건만 남아서 Count로는 새 기록을 알 수 없다)
        readonly Func<string> logDir;
        StutterNow now = new StutterNow();
        string[] games = new string[0];
        string[] allGames = new string[0];
        bool manual;
        volatile bool nowRead = true;   // 지난 측정 뒤로 화면이 지금 값을 읽어 갔다

        readonly Thread worker;
        volatile bool stop;
        readonly AutoResetEvent wake = new AutoResetEvent(false);

        // 아래는 작업 스레드에서만
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly int selfPid = Process.GetCurrentProcess().Id;
        PerformanceCounter pagesIn;
        readonly List<KeyValuePair<string, PerformanceCounter>> disks = new List<KeyValuePair<string, PerformanceCounter>>();
        DateTime disksAt = DateTime.MinValue;
        bool disksRebuilt;        // 이번 측정에서 디스크 목록을 다시 만들어 값이 없다
        bool idle;                // 게임도 없고 화면도 안 보고 있어 재지 않는 중
        int quietTicks;           // 화면이 읽어 가지 않은 채 지나간 측정 횟수 (시각 차이는 오래 켜 두면 넘쳐서 쓰지 않는다)
        long prevIdle, prevTotal;
        StutterEvent ev;          // 지금 진행 중 (opened가 false면 아직 후보)
        bool opened;
        int hot;
        Dictionary<int, ProcSample> before;
        double beforeAt;

        public StutterWatch(Func<string> logDir)
        {
            this.logDir = logDir;
            worker = new Thread(Run);
            worker.IsBackground = true;
            worker.Name = "PingWatch stutter";
        }

        public void Start()
        {
            worker.Start();
        }

        public void Dispose()
        {
            stop = true;
            wake.Set();
            worker.Join(3000);
        }

        // UI 타이머에서 2초마다. running: 지금 켜져 있는 등록 게임, manualOn: 사용자가 게임 모드를 켜 두었는지.
        public void SetGames(string[] running, bool manualOn, string[] all)
        {
            lock (gate)
            {
                games = running;
                manual = manualOn;
                allGames = all;
            }
        }

        public StutterNow Now
        {
            get
            {
                nowRead = true;
                lock (gate) return now;
            }
        }
        public int Count { get { lock (gate) return events.Count; } }
        public int Added { get { lock (gate) return added; } }

        public StutterEvent[] CopyEvents()
        {
            lock (gate) return events.ToArray();
        }

        void Run()
        {
            Native.SystemTimes(out prevIdle, out prevTotal);
            try { OpenCounters(); }
            catch { }
            while (!stop)
            {
                wake.WaitOne(1000);
                if (stop) break;
                try { Step(); }
                catch { }   // 카운터가 잠깐 깨져도 다음 초에 다시
            }
            // 끝낼 때의 예외가 스레드 밖으로 나가면 앱이 죽는다.
            try
            {
                if (ev != null && opened) Finish(ev);
            }
            catch { }
            try { CloseCounters(); }
            catch { }
        }

        void OpenCounters()
        {
            OpenPagesIn();
            OpenDisks();
        }

        // 아직 없을 때만 만든다. 시작할 때 실패했어도 디스크 목록을 다시 만들 때마다 다시 해 본다.
        void OpenPagesIn()
        {
            if (pagesIn != null) return;
            PerformanceCounter c = null;
            try
            {
                c = new PerformanceCounter("Memory", "Pages Input/sec", true);
                c.NextValue();   // 첫 값은 늘 0
                pagesIn = c;
            }
            catch
            {
                if (c != null)
                {
                    try { c.Dispose(); }
                    catch { }
                }
            }
        }

        // 디스크마다 따로 잰다: 합계(_Total)는 평균이라 게임 디스크 하나만 꽉 차면 놓친다.
        void OpenDisks()
        {
            foreach (var kv in disks) kv.Value.Dispose();
            disks.Clear();
            disksAt = DateTime.Now;
            try
            {
                var cat = new PerformanceCounterCategory("PhysicalDisk");
                foreach (string inst in cat.GetInstanceNames())
                {
                    if (inst == "_Total") continue;
                    var c = new PerformanceCounter("PhysicalDisk", "% Idle Time", inst, true);
                    try { c.NextValue(); }
                    catch
                    {
                        c.Dispose();   // 아직 목록에 없어 아래에서 닫히지 않는다
                        throw;
                    }
                    disks.Add(new KeyValuePair<string, PerformanceCounter>(DiskLabel(inst), c));
                }
            }
            catch
            {
                foreach (var kv in disks) kv.Value.Dispose();
                disks.Clear();
            }
        }

        void CloseCounters()
        {
            // 하나가 닫히지 않아도 나머지는 닫는다.
            if (pagesIn != null)
            {
                try { pagesIn.Dispose(); }
                catch { }
                pagesIn = null;
            }
            foreach (var kv in disks)
            {
                try { kv.Value.Dispose(); }
                catch { }
            }
            disks.Clear();
        }

        // "0 C: D:" -> "C: D:", 문자가 없는 디스크는 "디스크 0"
        static string DiskLabel(string inst)
        {
            int sp = inst.IndexOf(' ');
            string letters = sp >= 0 ? inst.Substring(sp + 1).Trim() : "";
            return letters.Length > 0 ? letters : "디스크 " + inst.Trim();
        }

        // 가장 바쁜 디스크의 바쁨 %. 못 재면 NaN.
        double ReadDisks(out string name)
        {
            name = "";
            disksRebuilt = false;
            // 시계가 뒤로 조정되면 지난 시간이 음수가 된다. 그때도 다시 만든다.
            double sinceMin = (DateTime.Now - disksAt).TotalMinutes;
            if (sinceMin >= 5 || sinceMin < 0)
            {
                OpenPagesIn();
                OpenDisks();   // USB 디스크를 꽂거나 뺀 경우. 방금 만든 카운터의 첫 값은 쓸 수 없어 이번에는 건너뛴다.
                disksRebuilt = true;
                return double.NaN;
            }
            double best = double.NaN;
            foreach (var kv in disks)
            {
                double idle;
                try { idle = kv.Value.NextValue(); }
                catch
                {
                    // 디스크를 뺐다 (카운터가 사라짐). 다음 초에 목록을 다시 만든다.
                    disksAt = DateTime.MinValue;
                    continue;
                }
                double busy = Math.Max(0, Math.Min(100, 100 - idle));
                if (double.IsNaN(best) || busy > best)
                {
                    best = busy;
                    name = kv.Key;
                }
            }
            return best;
        }

        // 쉬다가 다시 잴 때: 두 측정의 차이로 구하는 값들의 기준을 새로 잡는다.
        void Prime()
        {
            Native.SystemTimes(out prevIdle, out prevTotal);
            if (pagesIn != null)
            {
                try { pagesIn.NextValue(); }
                catch { }
            }
            string name;
            ReadDisks(out name);   // 5분이 지났으면 여기서 목록을 다시 만든다
            disksRebuilt = false;
        }

        void Step()
        {
            string[] g, all;
            bool man;
            lock (gate)
            {
                g = games;
                all = allGames;
                man = manual;
            }
            bool gaming = g.Length > 0 || man;
            if (nowRead)
            {
                nowRead = false;
                quietTicks = 0;
            }
            else if (quietTicks < 1000) quietTicks++;

            // 게임도 없고 진행 중인 기록도 없고 화면도 3번 넘게 안 읽어 갔으면 아무것도 재지 않는다.
            if (!gaming && ev == null && quietTicks > 3)
            {
                if (!idle)
                {
                    idle = true;
                    lock (gate) now = new StutterNow();   // 다시 열었을 때 오래된 값이 지금 값처럼 보이지 않게
                }
                return;
            }
            if (idle)
            {
                // 쉰 동안의 차이가 첫 값으로 나오지 않게 이번에는 기준만 잡는다.
                idle = false;
                Prime();
                return;
            }

            DateTime t = DateTime.Now;
            long idleTime, total;
            Native.SystemTimes(out idleTime, out total);
            double cpu = total - prevTotal > 0 ? Math.Max(0, Math.Min(100, 100.0 * (1 - (double)(idleTime - prevIdle) / (total - prevTotal)))) : 0;
            prevIdle = idleTime;
            prevTotal = total;

            long memTotal, memAvail;
            bool memOk = Native.MemoryStatus(out memTotal, out memAvail) && memTotal > 0;
            double mem = memOk ? 100.0 * (memTotal - memAvail) / memTotal : double.NaN;
            double pin = 0;
            if (pagesIn != null)
            {
                try { pin = pagesIn.NextValue(); }
                catch { }
            }
            string diskName;
            double disk = ReadDisks(out diskName);

            var n = new StutterNow();
            n.Cpu = cpu;
            n.Mem = mem;
            n.MemUsed = memOk ? memTotal - memAvail : 0;
            n.MemTotal = memOk ? memTotal : 0;
            n.Disk = disk;
            n.DiskName = diskName;
            n.Recording = gaming;
            n.Game = g.Length > 0 ? g[0] : man ? "수동" : null;
            lock (gate) now = n;

            bool cpuHit = cpu >= CpuLimit;
            bool memHit = !double.IsNaN(mem) && (mem >= MemHardLimit || (mem >= MemLimit && pin >= PagesInLimit));
            bool diskHit = !double.IsNaN(disk) && disk >= DiskLimit;

            if (gaming && (cpuHit || memHit || diskHit))
            {
                if (ev == null)
                {
                    // 첫 순간: 후보로 두고 프로그램별 누적값을 찍어 둔다. 다음 초에도 한계면 그 사이 사용량으로 범인을 찾는다.
                    ev = new StutterEvent();
                    ev.Start = t;
                    ev.Game = g.Length > 0 ? g[0] : null;
                    ev.Running = g;
                    ev.GameModeOn = man;
                    opened = false;
                    hot = 0;
                    before = Native.SnapshotProcesses();
                    beforeAt = clock.Elapsed.TotalSeconds;
                }
                hot++;
                ev.Last = t;
                ev.Quiet = 0;
                ev.Cpu |= cpuHit;
                ev.Mem |= memHit;
                ev.Disk |= diskHit;
                ev.PeakCpu = Math.Max(ev.PeakCpu, cpu);
                if (!double.IsNaN(mem)) ev.PeakMem = Math.Max(ev.PeakMem, mem);
                ev.PeakPagesIn = Math.Max(ev.PeakPagesIn, pin);
                if (!double.IsNaN(disk) && (double.IsNaN(ev.PeakDisk) || disk > ev.PeakDisk))
                {
                    ev.PeakDisk = disk;
                    ev.DiskName = diskName;
                }
                if (!opened && hot >= OpenAfter)
                {
                    opened = true;
                    Measure(ev, all);
                    before = null;
                }
                return;
            }

            if (ev == null) return;
            if (!opened)
            {
                // 디스크 목록을 다시 만든 한 번은 디스크 값이 없다. 디스크로 잡힌 후보는 다음 초에 이어서 본다.
                if (gaming && disksRebuilt && ev.Disk) return;
                ev = null;   // 한순간이었다
                before = null;
                return;
            }
            // 게임을 끄면 바로 끝낸다. 아니면 정상이 몇 초 이어질 때까지 기다린다.
            if (!gaming || ++ev.Quiet >= EndQuiet)
            {
                Finish(ev);
                ev = null;
            }
        }

        // 후보가 된 순간부터 지금까지의 프로그램별 사용량. 같은 이름의 여러 프로세스(크롬 탭 등)는 합친다.
        void Measure(StutterEvent e, string[] all)
        {
            Dictionary<int, ProcSample> after = Native.SnapshotProcesses();
            double sec = Math.Max(0.2, clock.Elapsed.TotalSeconds - beforeAt);
            int cores = Environment.ProcessorCount;
            var use = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
            var pidOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in after)
            {
                if (kv.Key == 0 || kv.Key == selfPid) continue;   // 0 = 유휴 프로세스 (CPU 시간이 '쉰 시간'이다)
                string name = kv.Value.Name;
                // svchost는 안에 든 윈도우 서비스가 제각각이라 묶지 않는다.
                string key = name.Equals("svchost", StringComparison.OrdinalIgnoreCase) ? "svchost#" + kv.Key : name;
                double[] a;
                if (!use.TryGetValue(key, out a))
                {
                    use[key] = a = new double[3];
                    pidOf[key] = kv.Key;
                }
                ProcSample b;
                if (before != null && before.TryGetValue(kv.Key, out b))
                {
                    if (kv.Value.Cpu >= 0 && b.Cpu >= 0) a[0] += (kv.Value.Cpu - b.Cpu) / (sec * 1e7 * cores) * 100;
                    if (kv.Value.Io >= 0 && b.Io >= 0) a[1] += (kv.Value.Io - b.Io) / 1024.0 / sec;
                }
                if (kv.Value.Mem > 0) a[2] += kv.Value.Mem;
            }
            Dictionary<int, List<string>> svc = null;
            bool svcLoaded = false;
            var gameNames = new HashSet<string>(all.Select(x => Path.GetFileNameWithoutExtension(x)), StringComparer.OrdinalIgnoreCase);
            e.Use = use;
            e.Label = key =>
            {
                if (!key.StartsWith("svchost#", StringComparison.Ordinal)) return gameNames.Contains(key) ? key + "(게임)" : key;
                if (!svcLoaded)
                {
                    svcLoaded = true;
                    try { svc = Checks.ServicesByPid(); }
                    catch { }
                }
                return MonitorEngine.ProcLabel(pidOf[key], "svchost", svc);
            };
        }

        void Finish(StutterEvent e)
        {
            e.Seconds = Math.Max(1, (int)Math.Round((e.Last - e.Start).TotalSeconds) + 1);
            Explain(e);
            e.Use = null;
            e.Label = null;
            lock (gate)
            {
                events.Add(e);
                added++;
                if (events.Count > Cap) events.RemoveAt(0);
            }
            try
            {
                string dir = logDir();
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "stutter.txt"), Text(e), new UTF8Encoding(true));
            }
            catch { }
        }

        // stutter.txt에 적고 '내용 복사'로 넘기는 글.
        public static string Text(StutterEvent e)
        {
            var sb = new StringBuilder();
            sb.AppendLine("[" + e.Start.ToString("yyyy-MM-dd HH:mm:ss", Fmt.Inv) + "] " + e.Seconds + "초 · " + e.Kind + " · " + e.Headline);
            foreach (string[] f in e.Facts) sb.AppendLine("    " + f[0] + ": " + f[1]);
            return sb.ToString();
        }

        static string Pct(double v)
        {
            return Math.Round(v).ToString("0") + "%";
        }

        static string Gb(double bytes)
        {
            return bytes >= 1024.0 * 1024 * 1024 ? (bytes / (1024.0 * 1024 * 1024)).ToString("0.0") + "GB" : (bytes / (1024.0 * 1024)).ToString("0") + "MB";
        }

        static bool IsGame(string label)
        {
            return label.EndsWith("(게임)", StringComparison.Ordinal);
        }

        // 한 줄 이유와 펼쳤을 때의 근거. 원인 순서: 메모리(모자라면 디스크까지 바빠진다) > CPU > 디스크.
        static void Explain(StutterEvent e)
        {
            var use = e.Use ?? new Dictionary<string, double[]>();
            Func<string, string> label = e.Label ?? (k => k);
            Func<int, double, int, List<KeyValuePair<string, double>>> top = (slot, min, count) => use
                .Where(kv => kv.Value[slot] >= min)
                .OrderByDescending(kv => kv.Value[slot])
                .Take(count)
                .Select(kv => new KeyValuePair<string, double>(label(kv.Key), kv.Value[slot]))
                .ToList();
            var cpu = top(0, 3, 4);
            var disk = top(1, 512, 3);
            var mem = top(2, 200.0 * 1024 * 1024, 4);
            Func<List<KeyValuePair<string, double>>, string> firstOther = list =>
            {
                foreach (var kv in list) if (!IsGame(kv.Key)) return kv.Key;
                return null;
            };

            string[] others = e.Running.Skip(1).ToArray();
            string otherNames = string.Join(", ", others.Select(GameScan.Title));
            string gameText = e.Game == null ? "게임 모드를 켠 동안" : GameScan.Title(e.Game) + (e.GameModeOn ? " (게임 모드 켜 둠)" : "");
            if (others.Length > 0) gameText += " · 같이 켜진 게임: " + otherNames;
            e.Facts.Add(new[] { "게임", gameText });

            e.Facts.Add(new[] { "CPU", "최고 " + Pct(e.PeakCpu) + (e.Cpu ? " (한계)" : "") +
                (cpu.Count > 0 ? " · " + string.Join(", ", cpu.Select(kv => kv.Key + " " + Pct(kv.Value))) : "") });
            string memText = "최고 " + Pct(e.PeakMem) + " 사용" + (e.Mem ? " (한계)" : "");
            if (e.PeakPagesIn >= PagesInLimit) memText += " · 모자라서 디스크에서 다시 읽는 중(초당 " + Gb(e.PeakPagesIn * 4096) + ")";
            if (mem.Count > 0) memText += " · " + string.Join(", ", mem.Select(kv => kv.Key + " " + Gb(kv.Value)));
            e.Facts.Add(new[] { "메모리", memText });
            string diskText = double.IsNaN(e.PeakDisk) ? "못 쟀어요" : "최고 " + Pct(e.PeakDisk) + " 바쁨" + (e.DiskName.Length > 0 ? " (" + e.DiskName + ")" : "") + (e.Disk ? " (한계)" : "");
            if (disk.Count > 0) diskText += " · " + string.Join(", ", disk.Select(kv => kv.Key + " " + Fmt.Rate(kv.Value)));
            e.Facts.Add(new[] { "디스크", diskText });

            // 같이 켜 둔 다른 게임이 얼마나 쓰고 있었는지 (여러 게임을 함께 켜 두는 경우를 위해 따로 보여 준다)
            var otherUse = new List<string>();
            foreach (string o in others)
            {
                double[] a;
                if (use.TryGetValue(Path.GetFileNameWithoutExtension(o), out a)) otherUse.Add(GameScan.Title(o) + " (CPU " + Pct(a[0]) + ", 메모리 " + Gb(a[2]) + ")");
            }
            if (otherUse.Count > 0) e.Facts.Add(new[] { "다른 게임", string.Join(", ", otherUse) });

            string advice;
            if (e.Mem)
            {
                e.Kind = "메모리";
                string s = firstOther(mem);
                e.Suspect = s ?? "";
                e.Headline = "메모리 부족 " + Pct(e.PeakMem) + (s != null ? " · " + s + " " + Gb(mem.First(kv => kv.Key == s).Value) : "");
                advice = s != null ? s + "처럼 메모리를 많이 쓰는 프로그램을 게임 중엔 꺼 주세요."
                                   : "메모리가 모자라요. 게임 중엔 다른 프로그램을 줄여 주세요.";
                if (others.Length > 0) advice += " 같이 켜 둔 " + otherNames + "도 메모리를 차지해요. 중요한 게임을 할 때는 끄는 게 가장 효과가 커요.";
                advice += " 자주 그러면 메모리 증설을 고려하세요.";
            }
            else if (e.Cpu)
            {
                e.Kind = "CPU";
                string s = firstOther(cpu.Where(kv => kv.Value >= 10).ToList());
                e.Suspect = s ?? "";
                bool gameTop = cpu.Count > 0 && IsGame(cpu[0].Key);
                e.Headline = "CPU 한계 " + Pct(e.PeakCpu) + (s != null ? " · " + s + " " + Pct(cpu.First(kv => kv.Key == s).Value)
                                                              : gameTop ? " · 게임이 대부분 사용" : "");
                if (s != null)
                    advice = s + "이(가) CPU를 많이 썼어요. 게임 중엔 꺼 주세요." +
                             (e.GameModeOn ? " 게임 모드는 이런 프로그램의 우선순위를 자동으로 낮춰요(관리자 실행 필요)." : " 게임 모드를 켜 두면 이런 프로그램의 우선순위를 자동으로 낮춰요.");
                else if (gameTop)
                    advice = "게임 자체가 CPU를 거의 다 썼어요. 게임의 최대 프레임(FPS 상한)이나 그래픽 옵션을 낮춰 보세요.";
                else
                    advice = "여러 프로그램이 조금씩 나눠 썼어요. 게임 중엔 쓰지 않는 프로그램을 꺼 주세요.";
            }
            else
            {
                e.Kind = "디스크";
                string s = firstOther(disk);
                e.Suspect = s ?? "";
                bool gameTop = disk.Count > 0 && IsGame(disk[0].Key);
                e.Headline = "디스크 한계" + (e.DiskName.Length > 0 ? " " + e.DiskName : "") + " " + Pct(e.PeakDisk) +
                             (s != null ? " · " + s : gameTop ? " · 게임이 읽는 중" : "");
                if (s != null)
                    advice = s + "의 디스크 작업(업데이트, 백신 검사, 다운로드 등)을 게임이 끝난 뒤로 미뤄 주세요.";
                else if (gameTop)
                    advice = "게임이 데이터를 읽는 중이었어요(로딩, 맵 이동). 하드디스크(HDD)라면 게임을 SSD로 옮기면 줄어요.";
                else
                    advice = "윈도우 작업일 수 있어요. 자주 그러면 디스크 상태를 점검해 보세요.";
            }
            e.Facts.Add(new[] { "조치", advice });
        }
    }
}
