using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace PingWatch
{
    // 감시 한 번당 폴더 하나: samples.csv(1초마다), events.txt(튐마다), summary.txt(튐마다 갱신 + 종료 시).
    sealed class SessionLog : IDisposable
    {
        static readonly Encoding Utf8Bom = new UTF8Encoding(true);
        public readonly string Dir;
        readonly object gate = new object();
        StreamWriter csv;
        StreamWriter events;
        bool disposed;
        volatile bool failed;   // 한 번 쓰기에 실패하면 이번 감시가 끝날 때까지 더 쓰지 않는다 (디스크가 꽉 찼을 때 매초 예외가 나지 않게)

        SessionLog(string dir)
        {
            Dir = dir;
        }

        // 기록을 못 쓰게 됐는지. 감시는 기록 없이 계속한다.
        public bool Failed { get { return failed; } }

        // 폴더를 못 만들어도 예외를 내지 않고, 아무것도 쓰지 않는 기록을 돌려준다.
        public static SessionLog Create(string root, DateTime start)
        {
            string dir = root;
            try
            {
                dir = Path.Combine(root, start.ToString("yyyy-MM-dd_HHmmss"));
                Directory.CreateDirectory(dir);
                return new SessionLog(dir);
            }
            catch
            {
                var s = new SessionLog(dir);
                s.failed = true;
                return s;
            }
        }

        // 오래된 기록 폴더를 지운다. 이 앱이 만든 이름(yyyy-MM-dd_HHmmss)이고 그 시각과 마지막으로 쓴 때가 모두 keepDays일보다 오래된 폴더만 지우고,
        // 지금 쓰는 폴더(keepDir)와 다른 이름의 폴더, 파일은 건드리지 않는다. 예외를 내지 않는다.
        public static void Prune(string root, int keepDays, string keepDir)
        {
            if (keepDays <= 0) return;
            string[] dirs;
            DateTime limit;
            string keepName;
            try
            {
                limit = DateTime.Now.AddDays(-keepDays);
                keepName = string.IsNullOrEmpty(keepDir) ? null : Path.GetFileName(keepDir);
                dirs = Directory.GetDirectories(root);
            }
            catch { return; }
            foreach (string dir in dirs)
            {
                // 폴더 하나를 못 지워도(열려 있는 파일 등) 나머지는 마저 본다.
                try
                {
                    string name = Path.GetFileName(dir);
                    if (string.Equals(name, keepName, StringComparison.OrdinalIgnoreCase)) continue;
                    DateTime t;
                    if (!DateTime.TryParseExact(name, "yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) continue;
                    if (t >= limit) continue;
                    // 며칠씩 이어진 감시는 시작한 날이 오래됐어도 최근까지 쓴 기록이다.
                    bool recent = false;
                    foreach (string file in Directory.GetFiles(dir))
                    {
                        if (File.GetLastWriteTime(file) >= limit)
                        {
                            recent = true;
                            break;
                        }
                    }
                    if (recent) continue;
                    Directory.Delete(dir, true);
                }
                catch { }
            }
        }

        public void Header(Target[] targets, bool hasHop)
        {
            lock (gate)
            {
                if (disposed || failed) return;
                try
                {
                    csv = new StreamWriter(Path.Combine(Dir, "samples.csv"), false, Utf8Bom);
                    csv.AutoFlush = true;   // 창을 닫거나 PC가 꺼져도 기록이 남도록
                    // 공유기 없는 연결에서는 첫 대상이 통신사 첫 장비라서, 칸 이름을 그 대상의 이름으로 적는다.
                    string gwLabel = "공유기";
                    foreach (Target t in targets)
                    {
                        if (t.Key == "gw" && !string.IsNullOrEmpty(t.Label))
                        {
                            gwLabel = t.Label;
                            break;
                        }
                    }
                    var sb = new StringBuilder("시각,").Append(gwLabel).Append("ms,통신사ms");
                    foreach (Target t in targets) if (!t.Local) sb.Append(",").Append(t.Label).Append("ms");
                    sb.Append(",업로드KBps,다운로드KBps,CPU%,튐");
                    csv.WriteLine(sb.ToString());
                }
                catch { Fail(); }
            }
        }

        // gate 아래에서만 부른다.
        void Fail()
        {
            failed = true;
            CloseWriters();
        }

        // gate 아래에서만 부른다. 닫다가 남은 내용을 못 써도 나머지는 마저 닫는다.
        void CloseWriters()
        {
            if (csv != null)
            {
                try { csv.Dispose(); }
                catch { }
            }
            if (events != null)
            {
                try { events.Dispose(); }
                catch { }
            }
            csv = null;
            events = null;
        }

        // 빈 칸 = 손실
        public void Sample(DateTime now, Target gw, Target hop, Target[] exts, double up, double down, double cpu, bool spike)
        {
            lock (gate)
            {
                if (disposed || failed || csv == null) return;
                try
                {
                    var sb = new StringBuilder(now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    sb.Append(',').Append(Num(gw.Rtt));
                    sb.Append(',').Append(hop == null ? "" : Num(hop.Rtt));
                    foreach (Target t in exts) sb.Append(',').Append(Num(t.Rtt));
                    sb.Append(',').Append(up.ToString("0", CultureInfo.InvariantCulture));
                    sb.Append(',').Append(down.ToString("0", CultureInfo.InvariantCulture));
                    sb.Append(',').Append(cpu.ToString("0", CultureInfo.InvariantCulture));
                    sb.Append(',').Append(spike ? "Y" : "");
                    csv.WriteLine(sb.ToString());
                }
                catch { Fail(); }
            }
        }

        public void Event(SpikeEvent e)
        {
            lock (gate)
            {
                if (disposed || failed) return;
                try
                {
                    if (events == null)
                    {
                        events = new StreamWriter(Path.Combine(Dir, "events.txt"), true, Utf8Bom);
                        events.AutoFlush = true;
                    }
                    // 첫 줄만 읽어도 '언제, 얼마나, 어디서, 왜'가 보이게 하고, 근거는 들여 쓴 줄로 뒤에 둔다.
                    events.WriteLine("[" + e.Start.ToString("HH:mm:ss") + "] " + e.Seconds + "초 · " + Categories.Short(e.Cat) + " · " + e.Headline);
                    foreach (string[] f in e.Facts) events.WriteLine("    " + f[0] + ": " + f[1]);
                }
                catch { Fail(); }
            }
        }

        public void Summary(string text)
        {
            lock (gate)
            {
                if (disposed) return;
                try { File.WriteAllText(Path.Combine(Dir, "summary.txt"), text, Utf8Bom); }
                catch { }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                CloseWriters();
            }
        }

        static string Num(double v)
        {
            return double.IsNaN(v) ? "" : v.ToString("0", CultureInfo.InvariantCulture);
        }
    }
}
