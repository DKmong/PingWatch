using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace PingWatch
{
    // 10분 한 칸의 합계. 지난 기록 화면과 보고서가 쓰고, 다음에 켰을 때 평소값의 시작점이 된다.
    sealed class HistorySlot
    {
        public const int Minutes = 10;

        public DateTime Start;           // 10분 경계 (현지 시각)
        public int Seconds;              // 감시한 시간
        public double Ping = double.NaN, P95 = double.NaN, Max = double.NaN;   // 외부까지의 핑: 가운데 값, 95%, 최대 (가장 빨리 응답한 외부 서버)
        public int Sent, Lost;           // 외부로 보낸 핑과 응답 없는 핑
        public int Spikes;               // 이 칸에서 시작한 튐
        public int SpikeSec;             // 튀고 있던 시간
        public readonly int[] CatSec = new int[Categories.All.Length];   // 그 시간을 지연이 시작된 구간별로
        public string Net = "";          // 어느 네트워크였는지 (Checks.NetworkId). 모르면 ""
        public string Usual = "";        // 대상별 평소값 "이름=ms;이름=ms"

        public static DateTime SlotOf(DateTime t)
        {
            return new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute / Minutes * Minutes, 0);
        }

        static string Num(double v)
        {
            return double.IsNaN(v) ? "" : v.ToString("0", CultureInfo.InvariantCulture);
        }

        public string ToLine()
        {
            var f = new List<string>
            {
                Start.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), Seconds.ToString(), Num(Ping), Num(P95), Num(Max),
                Sent.ToString(), Lost.ToString(), Spikes.ToString(), SpikeSec.ToString(),
            };
            f.AddRange(CatSec.Select(n => n.ToString()));
            f.Add(Net);
            f.Add(Usual.Replace(',', ' '));
            return string.Join(",", f);
        }

        // 읽을 수 없는 줄이면 null.
        public static HistorySlot Parse(string line)
        {
            string[] f = line.Split(',');
            int cats = Categories.All.Length;
            if (f.Length != 11 + cats) return null;
            var s = new HistorySlot();
            if (!DateTime.TryParseExact(f[0], "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out s.Start)) return null;
            if (!int.TryParse(f[1], out s.Seconds) || !int.TryParse(f[5], out s.Sent) || !int.TryParse(f[6], out s.Lost) ||
                !int.TryParse(f[7], out s.Spikes) || !int.TryParse(f[8], out s.SpikeSec)) return null;
            for (int i = 0; i < cats; i++)
            {
                if (!int.TryParse(f[9 + i], out s.CatSec[i])) return null;
            }
            s.Ping = Ms(f[2]);
            s.P95 = Ms(f[3]);
            s.Max = Ms(f[4]);
            s.Net = f[9 + cats];
            s.Usual = f[10 + cats];
            return s;
        }

        static double Ms(string s)
        {
            double v;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : double.NaN;
        }

        // Usual에 적힌 값. 없으면 "".
        public string Item(string key)
        {
            foreach (string part in Usual.Split(';'))
            {
                int eq = part.LastIndexOf('=');
                if (eq > 0 && string.Equals(part.Substring(0, eq), key, StringComparison.OrdinalIgnoreCase)) return part.Substring(eq + 1);
            }
            return "";
        }

        // 그 대상의 평소값. 적혀 있지 않으면 NaN.
        public double UsualOf(string key)
        {
            return Ms(Item(key));
        }
    }

    // 샘플을 받아 10분 칸을 채운다. 감시 엔진이 자기 잠금 아래에서 부른다.
    sealed class SlotBuilder
    {
        HistorySlot slot;
        double seconds, spikeSeconds;
        readonly double[] catSeconds = new double[Categories.All.Length];
        readonly int[] hist = new int[1002];
        int replies;

        // 샘플 하나. 칸이 바뀌었으면 끝난 칸을 돌려준다 (평소값과 네트워크는 부른 쪽이 채운다).
        public HistorySlot Add(DateTime now, double dt, Target[] exts, Verdict v, bool opened)
        {
            HistorySlot ended = null;
            DateTime at = HistorySlot.SlotOf(now);
            if (slot != null && slot.Start != at) ended = Take();
            if (slot == null) slot = new HistorySlot { Start = at };
            if (v.Active) seconds += dt;   // 외부가 답하지 않아 판정할 수 없던 시간은 '안정'이 아니라 감시하지 못한 시간이다
            double best = double.NaN;
            foreach (Target t in exts)
            {
                if (!SpikeJudge.Answering(t)) continue;   // 핑을 막아 두었거나 멈춘 서버의 무응답은 회선의 손실이 아니다
                slot.Sent++;
                if (double.IsNaN(t.Rtt)) slot.Lost++;
                else if (double.IsNaN(best) || t.Rtt < best) best = t.Rtt;
            }
            if (!double.IsNaN(best))
            {
                hist[Math.Min(hist.Length - 1, (int)best)]++;
                replies++;
                if (double.IsNaN(slot.Max) || best > slot.Max) slot.Max = best;
            }
            if (v.Spike)
            {
                spikeSeconds += dt;
                catSeconds[(int)v.Cat] += dt;
            }
            if (opened) slot.Spikes++;
            return ended;
        }

        // 지금까지 채운 칸을 끝내고 돌려준다. 없으면 null.
        public HistorySlot Take()
        {
            HistorySlot s = Peek();
            slot = null;
            seconds = spikeSeconds = 0;
            replies = 0;
            Array.Clear(catSeconds, 0, catSeconds.Length);
            Array.Clear(hist, 0, hist.Length);
            return s;
        }

        // 채우고 있는 칸의 지금까지 (화면 표시용 복사본). 없으면 null.
        public HistorySlot Peek()
        {
            if (slot == null) return null;
            var s = new HistorySlot
            {
                Start = slot.Start, Max = slot.Max, Sent = slot.Sent, Lost = slot.Lost, Spikes = slot.Spikes,
                Seconds = (int)Math.Round(seconds), SpikeSec = (int)Math.Ceiling(spikeSeconds), Ping = At(0.5), P95 = At(0.95),
            };
            for (int i = 0; i < catSeconds.Length; i++) s.CatSec[i] = (int)Math.Ceiling(catSeconds[i]);
            return s;
        }

        double At(double p)
        {
            if (replies == 0) return double.NaN;
            int k = Math.Min(replies - 1, (int)(p * replies)), seen = 0;
            for (int i = 0; i < hist.Length; i++)
            {
                seen += hist[i];
                if (seen > k) return i;
            }
            return hist.Length - 1;
        }
    }

    // 설정 파일과 같은 위치의 history.csv: 10분마다 한 줄. 기록 폴더(logs)를 지운 뒤에도 시간대별 흐름을 볼 수 있게 따로 둔다.
    // 네트워크는 공유기의 MAC 주소 대신 짧은 부호로 구분한다. 공유기와 통신사 장비의 IP 주소는 들어간다 (평소값의 이름과 경로).
    sealed class HistoryStore
    {
        const int KeepDays = 180;
        // 평소값은 최근 3일의 기록으로 정하고, 30분은 있어야 믿는다. 며칠 만에 켰으면 최근 2주 가운데 마지막 2시간을 본다.
        // 더 길게 잡으면 통신사 경로가 바뀐 뒤 오랫동안, 켤 때마다 예전 평소값과 비교해 없는 튐을 만든다.
        const int SeedDays = 14, SeedFresh = 3, SeedMin = 3, SeedOld = 12;
        const int RouteMax = 8;
        public const string RouteKey = "route";
        const string Header = "시각,감시초,핑ms,95%ms,최대ms,보냄,손실,튐,튐초,PC~공유기초,집회선초,통신사너머초,공유기너머초,네트워크,평소값";

        readonly object gate = new object();
        readonly List<HistorySlot> slots = new List<HistorySlot>();   // 시각 순
        readonly ManualResetEvent ready = new ManualResetEvent(false);
        readonly string path;
        int version;
        bool importing;                  // 예전 기록을 가져오는 중 (gate 아래)
        bool unread;                     // 파일이 있는데 아직 읽지 못했다 (다른 프로그램이 잡고 있다). 그대로 통째로 다시 쓰면 그 안의 기록이 사라진다 (gate 아래)
        bool unsaved;                    // 파일에 적지 못한 칸이 있다 (gate 아래)
        volatile bool stop;

        public HistoryStore(string path)
        {
            this.path = path;
        }

        public static string DefaultPath { get { return Path.Combine(Settings.DataDir, "history.csv"); } }

        // 내용이 바뀔 때마다 올라간다 (화면 갱신 판단용).
        public int Version { get { lock (gate) return version; } }

        public void Stop()
        {
            stop = true;
        }

        // 파일을 읽는다. 파일이 없으면 그동안의 감시 기록(logRoot)을 지금의 판정 기준으로 다시 읽어 채운다. 스레드 풀에서 돈다.
        public void Load(string logRoot, int spikeMs)
        {
            DateTime started = DateTime.Now;
            bool exists = File.Exists(path);
            lock (gate) importing = !exists;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (exists) lock (gate) Read();
                    ready.Set();   // 평소값은 파일에서만 가져오므로 아래의 긴 작업을 기다리게 하지 않는다
                    if (!exists) Import(logRoot, spikeMs, started);
                }
                catch { }
                finally { ready.Set(); }
            });
        }

        // 가져오기가 끝날 때까지 파일을 만들지 않는다: 도중에 앱을 꺼서 파일만 남으면 예전 기록을 다시는 가져오지 않는다.
        // 끄느라 그만뒀으면 다음에 켤 때 이번 감시의 기록까지 함께 다시 읽는다.
        void Import(string logRoot, int spikeMs, DateTime started)
        {
            List<HistorySlot> old;
            try { old = LogImport.Run(logRoot, spikeMs, started, () => stop); }
            catch { old = new List<HistorySlot>(); }
            if (stop) return;
            lock (gate)
            {
                importing = false;
                slots.InsertRange(0, old);
                slots.Sort((a, b) => a.Start.CompareTo(b.Start));
                version++;
                Rewrite();
            }
        }

        public bool Wait(int ms)
        {
            return ready.WaitOne(ms);
        }

        // gate 아래에서.
        void Read()
        {
            unread = true;
            DateTime limit = DateTime.Now.AddDays(-KeepDays);
            bool expired = false;
            var list = new List<HistorySlot>();
            foreach (string line in SessionLog.Lines(path))
            {
                HistorySlot s = HistorySlot.Parse(line);
                if (s == null) continue;
                if (s.Start < limit) expired = true;
                else list.Add(s);
            }
            unread = false;
            slots.InsertRange(0, list);
            slots.Sort((a, b) => a.Start.CompareTo(b.Start));   // PC 시계를 뒤로 돌린 적이 있으면 순서가 섞여 있다
            version++;
            if (expired) Rewrite();
        }

        // gate 아래에서. 임시 파일에 다 쓴 뒤 바꿔치기한다 (쓰다가 꺼져도 기록이 비지 않게).
        void Rewrite()
        {
            string tmp = path + ".tmp";
            unsaved = true;
            try
            {
                if (unread) Read();
                File.WriteAllLines(tmp, new[] { Header }.Concat(slots.Select(s => s.ToLine())), new UTF8Encoding(true));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                unsaved = false;
            }
            catch
            {
                try { File.Delete(tmp); }
                catch { }
            }
        }

        // 끝난 칸을 더하고 파일 끝에 적는다. 쓰지 못해도 이번 실행에서는 화면에 보인다.
        public void Append(HistorySlot s)
        {
            if (s == null || s.Seconds < 1) return;
            lock (gate)
            {
                int at = slots.Count;
                while (at > 0 && slots[at - 1].Start > s.Start) at--;
                slots.Insert(at, s);
                version++;
                if (importing) return;   // 다 가져온 뒤 한꺼번에 적는다
                if (unsaved || unread)
                {
                    Rewrite();   // 엑셀로 열어 둔 동안 적지 못한 것까지 다시 적는다
                    return;
                }
                try
                {
                    bool fresh = !File.Exists(path);
                    File.AppendAllText(path, (fresh ? Header + Environment.NewLine : "") + s.ToLine() + Environment.NewLine, new UTF8Encoding(fresh));
                }
                catch { unsaved = true; }
            }
        }

        public HistorySlot[] Since(DateTime from)
        {
            lock (gate) return slots.Where(s => s.Start >= from).ToArray();
        }

        // 같은 네트워크에서 dests 가운데 하나까지의 평소 경로로 적어 둔 것 (RouteWatch.Pack) 중 가장 빨랐던 것. 없으면 "".
        // 가장 빠른 것을 고르는 건 내내 혼잡하던 날에 적힌 경로를 평소 모습으로 쓰지 않으려고.
        public string RouteOf(string net, IPAddress[] dests)
        {
            string best = "";
            if (string.IsNullOrEmpty(net)) return best;
            double least = double.PositiveInfinity;
            DateTime from = DateTime.Now.AddDays(-SeedDays);
            int found = 0;
            lock (gate)
            {
                for (int i = slots.Count - 1; i >= 0 && slots[i].Start >= from && found < RouteMax; i--)
                {
                    if (slots[i].Net != net) continue;
                    string route = slots[i].Item(RouteKey);
                    int end = route.LastIndexOf('/') + 1, colon = route.LastIndexOf(':');
                    IPAddress dest;
                    double rtt;
                    if (colon <= end || !IPAddress.TryParse(route.Substring(end, colon - end), out dest) || !dests.Contains(dest) ||
                        !double.TryParse(route.Substring(colon + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out rtt)) continue;
                    found++;
                    if (rtt >= least) continue;
                    least = rtt;
                    best = route;
                }
            }
            return best;
        }

        // 같은 네트워크에서 그 대상의 평소값. 기록이 모자라면 NaN.
        public double UsualOf(string net, string key)
        {
            if (string.IsNullOrEmpty(net)) return double.NaN;
            List<double> values = Levels(net, key, SeedFresh, int.MaxValue);
            if (values.Count < SeedMin) values = Levels(net, key, SeedDays, SeedOld);
            if (values.Count < SeedMin) return double.NaN;
            values.Sort();
            return values[values.Count / 4];   // 혼잡하던 칸의 값에 끌려가지 않게 작은 쪽에서
        }

        // 최근 days일의 칸에 적힌 그 대상의 평소값. 새것부터 max개까지.
        List<double> Levels(string net, string key, int days, int max)
        {
            var values = new List<double>();
            DateTime from = DateTime.Now.AddDays(-days);
            lock (gate)
            {
                for (int i = slots.Count - 1; i >= 0 && slots[i].Start >= from && values.Count < max; i--)
                {
                    if (slots[i].Net != net) continue;
                    double v = slots[i].UsualOf(key);
                    if (!double.IsNaN(v)) values.Add(v);
                }
            }
            return values;
        }
    }

    // logs 폴더의 samples.csv를 지금의 판정 기준으로 다시 읽어 10분 칸을 만든다. history.csv가 생기기 전의 기록을 살리려고 처음 한 번만 쓴다.
    static class LogImport
    {
        public static List<HistorySlot> Run(string logRoot, int spikeMs, DateTime before, Func<bool> cancel)
        {
            var all = new List<HistorySlot>();
            if (!Directory.Exists(logRoot)) return all;
            foreach (string dir in Directory.GetDirectories(logRoot).OrderBy(d => d, StringComparer.Ordinal))
            {
                DateTime start;
                if (cancel()) break;
                if (!SessionLog.StartOf(dir, out start) || start >= before.AddSeconds(-1)) continue;   // 지금 쓰고 있는 폴더는 엔진이 센다
                try { all.AddRange(Session(File.ReadLines(Path.Combine(dir, "samples.csv"), Encoding.UTF8), spikeMs)); }
                catch { }   // 한 폴더를 못 읽어도 나머지는 계속
            }
            return all;
        }

        // 감시 한 번의 samples.csv.
        public static List<HistorySlot> Session(IEnumerable<string> lines, int spikeMs)
        {
            var result = new List<HistorySlot>();
            var head = new List<string[]>();
            string[] names = null;
            Target gw = null, hop = null;
            Target[] exts = null;
            SpikeJudge judge = null;
            var builder = new SlotBuilder();
            DateTime prev = DateTime.MinValue, quietUntil = DateTime.MinValue;
            int up = 0, step = 1;

            Action<string[]> feed = f =>
            {
                DateTime t;
                if (f.Length <= up || !Time(f[0], out t)) return;
                double gap = prev == DateTime.MinValue ? 0 : (t - prev).TotalSeconds;
                double dt = Math.Max(0, Math.Min(15, gap));   // 일시정지나 절전으로 비는 시간은 세지 않는다
                if (gap > step + 15) quietUntil = t.AddSeconds(15);   // 자다 깬 직후 랜이 붙는 동안의 손실은 그때도 튐으로 기록하지 않았다
                prev = t;
                SpikeJudge.Feed(gw, Ms(f[1]));
                SpikeJudge.Feed(hop, Ms(f[2]));
                for (int i = 0; i < exts.Length; i++) SpikeJudge.Feed(exts[i], Ms(f[3 + i]));
                bool was = judge.Open;
                Verdict v = judge.Judge(gw, hop, exts, t < quietUntil);
                HistorySlot done = builder.Add(t, dt, exts, v, v.Spike && !was);
                if (done != null) result.Add(done);
            };

            foreach (string line in lines)
            {
                string[] f = line.Split(',');
                if (names == null)
                {
                    names = f;
                    up = Array.FindIndex(names, n => n.StartsWith("업로드", StringComparison.Ordinal));
                    if (up < 4) return result;   // 외부 서버 칸이 없는, 모르는 형식
                    continue;
                }
                // 측정 간격은 파일에 적혀 있지 않아서 앞쪽 줄들의 시각으로 알아낸다.
                if (judge == null)
                {
                    head.Add(f);
                    if (head.Count < 120) continue;
                }
                if (judge == null) step = Begin(head, spikeMs, up, names, out judge, out gw, out hop, out exts);
                if (head.Count > 0)
                {
                    foreach (string[] h in head) feed(h);
                    head.Clear();
                }
                else feed(f);
            }
            if (judge == null && head.Count > 0)
            {
                step = Begin(head, spikeMs, up, names, out judge, out gw, out hop, out exts);
                foreach (string[] h in head) feed(h);
            }
            HistorySlot last = builder.Take();
            if (last != null) result.Add(last);
            return result;
        }

        // 판정에 필요한 것을 만들고 측정 간격(초, 올림)을 돌려준다.
        static int Begin(List<string[]> head, int spikeMs, int up, string[] names, out SpikeJudge judge, out Target gw, out Target hop, out Target[] exts)
        {
            DateTime a, b;
            int interval = 1000;
            if (head.Count > 10 && Time(head[0][0], out a) && Time(head[head.Count - 1][0], out b) && b > a)
                interval = Math.Max(200, Math.Min(10000, (int)((b - a).TotalMilliseconds / (head.Count - 1))));
            judge = new SpikeJudge(spikeMs, interval);
            gw = new Target("gw", names[1], null, true, 0, interval);
            hop = new Target("hop", names[2], null, true, 0, interval);
            exts = new Target[up - 3];
            for (int i = 0; i < exts.Length; i++) exts[i] = new Target("ext" + i, names[3 + i], null, false, 0, interval);
            return (interval + 999) / 1000;
        }

        static double Ms(string s)
        {
            int v;
            return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out v) ? v : double.NaN;
        }

        // "yyyy-MM-dd HH:mm:ss". 며칠치는 수십만 줄이라 자리로 바로 읽는다.
        static bool Time(string s, out DateTime t)
        {
            t = DateTime.MinValue;
            if (s.Length != 19) return false;
            int y = Two(s, 0) * 100 + Two(s, 2), mo = Two(s, 5), d = Two(s, 8), h = Two(s, 11), mi = Two(s, 14), se = Two(s, 17);
            if (y < 2000 || mo < 1 || mo > 12 || d < 1 || h < 0 || h > 23 || mi < 0 || mi > 59 || se < 0 || se > 59 || d > DateTime.DaysInMonth(y, mo)) return false;
            t = new DateTime(y, mo, d, h, mi, se);
            return true;
        }

        static int Two(string s, int at)
        {
            int a = s[at] - '0', b = s[at + 1] - '0';
            return a < 0 || a > 9 || b < 0 || b > 9 ? -10000 : a * 10 + b;
        }
    }

    // 지난 감시의 events.txt를 다시 읽는다.
    static class PastLog
    {
        sealed class Cached
        {
            public long Length;
            public SpikeEvent[] Events;
        }

        static readonly Dictionary<string, Cached> cache = new Dictionary<string, Cached>(StringComparer.OrdinalIgnoreCase);
        static readonly Regex FirstLine = new Regex(@"^\[(?:(\d{4}-\d\d-\d\d) )?(\d\d:\d\d:\d\d)\] (\d+)초 · (.+)$");
        static readonly Regex Peak = new Regex(@"^최대 (\d+)ms(?:\(([+-]\d+)\))?$");
        static readonly Regex LossRate = new Regex(@"^손실 ([\d.]+)%$");

        // from 이후 to 전에 시작한 튐을 시간순으로. skipDir: 지금 쓰고 있는 폴더 (감시 중인 목록을 따로 쓴다). 디스크를 읽으므로 스레드 풀에서 부른다.
        public static List<SpikeEvent> Between(string logRoot, DateTime from, DateTime to, string skipDir)
        {
            var list = new List<SpikeEvent>();
            string[] dirs;
            try { dirs = Directory.GetDirectories(logRoot); }
            catch { return list; }
            foreach (string dir in dirs)
            {
                DateTime start;
                if (!SessionLog.StartOf(dir, out start) || start >= to || string.Equals(dir, skipDir, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var file = new FileInfo(Path.Combine(dir, "events.txt"));
                    if (!file.Exists || file.LastWriteTime < from) continue;
                    foreach (SpikeEvent e in Read(file, start))
                    {
                        if (e.Start >= from && e.Start < to) list.Add(e);
                    }
                }
                catch { }
            }
            list.Sort((a, b) => a.Start.CompareTo(b.Start));
            return list;
        }

        // 감시 한 번의 기록 전부. 읽을 수 없으면 빈 배열.
        public static SpikeEvent[] Of(string dir)
        {
            try
            {
                DateTime start;
                var file = new FileInfo(Path.Combine(dir, "events.txt"));
                return SessionLog.StartOf(dir, out start) && file.Exists ? Read(file, start) : new SpikeEvent[0];
            }
            catch { return new SpikeEvent[0]; }
        }

        // 남아 있는 기록 가운데 가장 먼저 시작한 감시의 시각. 없으면 지금.
        public static DateTime Oldest(string logRoot)
        {
            DateTime least = DateTime.Now, start;
            try
            {
                foreach (string dir in Directory.GetDirectories(logRoot))
                    if (SessionLog.StartOf(dir, out start) && start < least) least = start;
            }
            catch { }
            return least;
        }

        static SpikeEvent[] Read(FileInfo file, DateTime start)
        {
            lock (cache)
            {
                Cached c;
                if (cache.TryGetValue(file.FullName, out c) && c.Length == file.Length) return c.Events;
                c = new Cached { Length = file.Length, Events = Parse(SessionLog.Lines(file.FullName), start).ToArray() };
                cache[file.FullName] = c;
                return c.Events;
            }
        }

        // SessionLog.Text가 적은 형식. 날짜가 없는 예전 줄은 감시를 시작한 날부터 세고, 시각이 거꾸로 가면 다음 날로 본다.
        public static List<SpikeEvent> Parse(IEnumerable<string> lines, DateTime sessionStart)
        {
            var list = new List<SpikeEvent>();
            SpikeEvent e = null;
            DateTime day = sessionStart.Date, last = sessionStart;
            foreach (string line in lines)
            {
                if (line.StartsWith("    ", StringComparison.Ordinal))
                {
                    int colon = line.IndexOf(": ", StringComparison.Ordinal);
                    if (e == null || colon < 0) continue;
                    string name = line.Substring(4, colon - 4), value = line.Substring(colon + 2);
                    if (name == SessionLog.KindLabel) e.Kind = value;
                    else e.Facts.Add(new[] { name, value });
                    continue;
                }
                e = null;
                Match m = FirstLine.Match(line);
                if (!m.Success) continue;
                TimeSpan time;
                DateTime date;
                if (!TimeSpan.TryParseExact(m.Groups[2].Value, @"hh\:mm\:ss", CultureInfo.InvariantCulture, out time)) continue;
                if (m.Groups[1].Success)
                {
                    if (!DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) continue;
                }
                else
                {
                    if (day + time < last.AddMinutes(-1)) day = day.AddDays(1);
                    date = day;
                    last = day + time;
                }
                string[] parts = m.Groups[4].Value.Split(new[] { " · " }, StringSplitOptions.None);
                Category cat;
                bool noRouter;
                if (!Categories.FromShort(parts[0], out cat, out noRouter)) continue;
                e = new SpikeEvent { Start = date + time, Cat = cat, NoRouter = noRouter };
                int.TryParse(m.Groups[3].Value, out e.Seconds);
                e.Last = e.Start.AddSeconds(e.Seconds);
                int head = 1;
                if (parts.Length > 1)
                {
                    Match p = Peak.Match(parts[1]), l = LossRate.Match(parts[1]);
                    if (p.Success)
                    {
                        e.PeakExt = double.Parse(p.Groups[1].Value, CultureInfo.InvariantCulture);
                        if (p.Groups[2].Success) e.PeakExcess = double.Parse(p.Groups[2].Value, CultureInfo.InvariantCulture);
                        head = 2;
                    }
                    else if (l.Success)
                    {
                        e.IsLoss = true;
                        double.TryParse(l.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out e.LossPct);
                        head = 2;
                    }
                    else if (parts[1] == SessionLog.NoReply) head = 2;
                }
                e.Headline = string.Join(" · ", parts.Skip(head));
                e.Kind = SpikeKinds.Guess(e);
                list.Add(e);
            }
            // 예전 형식에는 최대 핑이 첫 줄에 없다. 아래에 적힌 '핑 (평소→최대)'에서 가져온다.
            foreach (SpikeEvent s in list)
            {
                if (!s.IsLoss && double.IsNaN(s.PeakExt)) FillPeak(s);
            }
            return list;
        }

        static readonly Regex Change = new Regex(@"(?:(\d+)→)?(\d+)ms");

        // "공유기 2→3ms · 통신사 6→69ms · 8.8.8.8 42→125ms · 1.1.1.1 10→93ms": 앞의 공유기·통신사를 뺀 외부 서버 가운데 가장 큰 값.
        static void FillPeak(SpikeEvent e)
        {
            string[] fact = e.Facts.FirstOrDefault(f => f[0].StartsWith("핑 (", StringComparison.Ordinal));
            if (fact == null) return;
            foreach (string part in fact[1].Split(new[] { " · " }, StringSplitOptions.None))
            {
                if (part.StartsWith("공유기 ", StringComparison.Ordinal) || part.StartsWith("통신사 ", StringComparison.Ordinal) ||
                    part.StartsWith("첫 구간 ", StringComparison.Ordinal) || part.StartsWith("내 PC ", StringComparison.Ordinal)) continue;
                Match m = Change.Match(part.Substring(part.LastIndexOf(' ') + 1));
                if (!m.Success) continue;
                double peak = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                if (!double.IsNaN(e.PeakExt) && peak <= e.PeakExt) continue;
                e.PeakExt = peak;
                e.PeakExcess = m.Groups[1].Success ? peak - double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : double.NaN;
            }
        }
    }
}
