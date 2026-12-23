using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;

namespace PingWatch
{
    // 판정과 기록 형식의 시험. test.bat이 src와 함께 빌드해 실행한다.
    // 네트워크와 지금 시각을 쓰지 않아서 언제 어디서 돌려도 결과가 같다.
    static class Tests
    {
        static int failed;

        static void Check(bool ok, string what)
        {
            Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
            if (!ok) failed++;
        }

        // 감시를 흉내 낸다 (기본은 1초에 한 번). 평소 핑: 공유기 2, 통신사 6, 외부 41과 10ms에 0~2ms의 흔들림.
        sealed class Line
        {
            public readonly Target Gw, Hop;
            public readonly Target[] Exts;
            public readonly SpikeJudge Judge;
            public readonly LossWatch Loss;
            public readonly List<LossSpan> Spans = new List<LossSpan>();
            public double[] Usual = { 2, 6, 41, 10 };
            public int Events;
            int count;
            readonly double interval;
            static readonly DateTime Start = new DateTime(2026, 1, 1, 12, 0, 0);

            public Line(int intervalMs = 1000)
            {
                interval = intervalMs / 1000.0;
                Gw = new Target("gw", "공유기", null, true, 0, intervalMs);
                Hop = new Target("hop", "통신사", null, true, 0, intervalMs);
                Exts = new[] { new Target("ext0", "8.8.8.8", null, false, 0, intervalMs), new Target("ext1", "1.1.1.1", null, false, 0, intervalMs) };
                Judge = new SpikeJudge(40, intervalMs);
                Loss = new LossWatch(intervalMs);
            }

            // 지난 기록의 평소값에서 시작한다.
            public Line Seeded()
            {
                Gw.Recent.Seed(Usual[0]);
                Hop.Recent.Seed(Usual[1]);
                Exts[0].Recent.Seed(Usual[2]);
                Exts[1].Recent.Seed(Usual[3]);
                return this;
            }

            // 평소에 add를 더한 값으로 한 번 잰다 (NaN = 손실).
            public Verdict Step(double gw, double hop, double ext0, double ext1)
            {
                double second = ++count * interval;
                int wobble = count * 7 % 3;
                SpikeJudge.Feed(Gw, Usual[0] + gw + wobble % 2);
                SpikeJudge.Feed(Hop, Usual[1] + hop + wobble);
                SpikeJudge.Feed(Exts[0], Usual[2] + ext0 + wobble);
                SpikeJudge.Feed(Exts[1], Usual[3] + ext1 + wobble);
                bool was = Judge.Open;
                Verdict v = Judge.Judge(Gw, Hop, Exts, false);
                if (v.Spike && !was) Events++;
                LossSpan s = Loss.Add(second, Start.AddSeconds(second), Gw, Hop, Exts, !v.Active || Judge.Open);
                if (s != null) Spans.Add(s);
                return v;
            }

            // samples번 같은 상태로 잰다. 튄 횟수를 구간별로 세어 돌려준다.
            public int[] Run(int samples, double gw, double hop, double ext0, double ext1)
            {
                var n = new int[Categories.All.Length];
                for (int i = 0; i < samples; i++)
                {
                    Verdict v = Step(gw, hop, ext0, ext1);
                    if (v.Spike) n[(int)v.Cat]++;
                }
                return n;
            }

            public int[] Calm(int samples) { return Run(samples, 0, 0, 0, 0); }
        }

        const double Lost = double.NaN;

        static void Congestion()
        {
            Console.WriteLine("오래 이어지는 혼잡");
            var l = new Line();
            l.Calm(300);
            int[] n = l.Run(360, 80, 80, 80, 80);
            Check(n.Sum() == 360 && l.Events == 1, "6분 내내 튄 것이 한 건으로 빠짐없이 기록된다");
            Check(n[(int)Category.Local] == 360, "공유기부터 늘었으면 끝까지 PC~공유기로 본다 (통신사 탓으로 바뀌지 않는다)");
            Check(l.Calm(4).Sum() == 0 && l.Judge.Open && l.Calm(1).Sum() == 0 && !l.Judge.Open, "4초로는 안 끝나고 5초 조용하면 끝난다");

            l = new Line { Usual = new double[] { 2, 30, 70, 60 } };
            l.Calm(120);
            Check(l.Run(30, 0, 50, 50, 50)[(int)Category.Line] == 30, "통신사 구간의 평소 핑이 30ms여도 +50ms를 집 회선으로 알아본다");
            Check(l.Calm(10).Sum() == 0 && l.Run(30, 0, 3, 90, 90)[(int)Category.Beyond] == 30, "통신사 구간이 멀쩡하면 통신사 너머");
            Check(l.Calm(10).Sum() == 0 && l.Run(30, 30, 30, 150, 150)[(int)Category.Beyond] == 30, "공유기가 우연히 30ms 흔들린 것을 +150ms의 원인으로 보지 않는다");

            l = new Line();
            l.Calm(300);
            Check(SpikeJudge.Lifted(l.Exts, 40) == 0, "조용할 때는 평소값이 올라가 있지 않다");
            l.Run(3600, 0, 0, 100, 100);
            Check(!l.Judge.Open && SpikeJudge.Lifted(l.Exts, 40) >= 95, "한 시간째 느려서 더는 튐으로 안 잡혀도, 평소값이 올라가 있다는 것은 안다");
            l.Run(6 * 3600, 0, 0, 100, 100);
            Check(SpikeJudge.Lifted(l.Exts, 40) == 0, "6시간 내내 그대로면 경로가 바뀐 것으로 본다");
        }

        static void Boundaries()
        {
            Console.WriteLine("튐의 시작과 끝");
            var l = new Line();
            l.Calm(120);
            Check(l.Run(60, 0, 0, 200, 0).Sum() == 0, "외부 서버 한 곳만 느린 것은 튐이 아니다");
            for (int i = 0; i < 80; i++) l.Step(0, 0, i % 8 == 0 ? 50 : 30, i % 8 == 0 ? 50 : 30);
            Check(l.Events == 1, "기준 언저리를 오르내려도 한 건이다");

            l = new Line();
            l.Calm(600);
            int recorded = l.Run(600, 0, 0, 60, 60).Sum();
            Check(recorded > 400 && recorded < 500 && !l.Judge.Open, "경로가 아예 바뀌면 7~8분 뒤 새 평소값을 따라간다 (" + recorded + "초)");

            l = new Line();
            l.Calm(300);
            int[] n = l.Run(1500, Lost, Lost, Lost, Lost);
            Check(n[(int)Category.Local] == 1500 && l.Events == 1, "25분 끊겨 있어도 평소값을 잊지 않는다");
            Check(l.Calm(60).Sum() == 0, "다시 붙으면 바로 조용하다");

            l = new Line();
            Check(l.Run(60, 80, 80, 80, 80).Sum() == 0, "지난 기록 없이 혼잡할 때 켜면 그 값에서 시작한다");
            l = new Line().Seeded();
            Check(l.Run(60, 80, 80, 80, 80)[(int)Category.Local] == 60, "지난 평소값이 있으면 혼잡할 때 켜도 처음부터 튐으로 본다");
            l = new Line().Seeded();
            Check(l.Run(600, 0, 0, Lost, Lost).Sum() == 0 && !l.Judge.Open, "핑을 막는 망에서 켜면 지난 평소값이 있어도 튐이 아니다");
            l = new Line().Seeded();
            l.Run(300, 0, 0, 100, 100);
            Check(l.Exts[0].Recent.Level < 50 && l.Exts[0].Recent.Measured > 135, "기록에는 가져온 평소값이 아니라 실제로 잰 값을 적는다");
        }

        static void Silence()
        {
            Console.WriteLine("응답하지 않는 구간");
            var l = new Line();
            l.Calm(120);
            l.Run(30, 0, Lost, 0, 0);
            Check(l.Run(20, 0, Lost, 90, 90)[(int)Category.Remote] == 20, "통신사 장비가 답하지 않게 됐으면 '통신사 구간은 멀쩡하다'고 하지 않는다");
            l = new Line();
            l.Calm(120);
            l.Run(30, Lost, 0, 0, 0);
            Check(l.Run(20, Lost, Lost, Lost, Lost)[(int)Category.Line] + l.Run(1, Lost, Lost, Lost, Lost)[(int)Category.Line] == 21,
                "원래 답하지 않던 공유기를 끊긴 원인으로 몰지 않는다");

            l = new Line().Seeded();
            l.Run(300, 0, 0, Lost, 0);
            l.Run(3600, 0, 0, Lost, 100);
            Check(SpikeJudge.Lifted(l.Exts, 40) >= 95, "핑을 막아 둔 서버가 섞여 있어도 평소값이 올라가 있다는 것을 안다");
            l = new Line();
            l.Calm(300);
            l.Run(300, 0, 0, Lost, 0);
            l.Run(3600, 0, 0, Lost, 100);
            Check(SpikeJudge.Lifted(l.Exts, 40) >= 95, "감시하는 사이에 멈춘 서버가 있어도 마찬가지다");

            l = new Line();
            var slots = new SlotBuilder();
            DateTime at = new DateTime(2026, 1, 1, 12, 0, 0);
            Func<int, double, double, HistorySlot> run = (samples, a, b) =>
            {
                for (int i = 0; i < samples; i++, at = at.AddSeconds(1)) slots.Add(at, 1, l.Exts, l.Step(0, 0, a, b), false);
                return slots.Peek();
            };
            run(60, 0, 0);
            Check(run(400, Lost, 0).Lost <= 10, "서버 한 곳이 멈춘 것을 회선의 손실로 적지 않는다");
            int before = run(60, 0, 0).Lost;
            Check(run(30, Lost, Lost).Lost - before == 60, "다 같이 끊긴 것은 모두 손실로 적는다");
        }

        // every번에 한 번씩, 외부 두 곳을 번갈아 잃는다. near면 그 사이에 공유기 핑도 잃는다. deaf: 통신사 장비가 이만큼에 한 번씩 늘 답하지 않는다.
        static Line Leak(int samples, int every, bool near = false, bool both = true, int intervalMs = 1000, int deaf = int.MaxValue)
        {
            var l = new Line(intervalMs);
            for (int i = 1; i <= 600; i++) l.Step(0, i % deaf == 0 ? Lost : 0, 0, 0);
            for (int i = 1; i <= samples; i++)
            {
                bool hit = i % every == 0, first = !both || i / every % 2 == 0, close = near && i % every == every / 2;
                l.Step(close ? Lost : 0, close || i % deaf == 0 ? Lost : 0, hit && first ? Lost : 0, hit && !first ? Lost : 0);
            }
            l.Calm(Math.Max(120, 120 * 1000 / intervalMs));   // 손실 구간이 끝날 만큼
            return l;
        }

        static void Losses()
        {
            Console.WriteLine("띄엄띄엄 빠지는 패킷");
            Line l = Leak(300, 17);
            Check(l.Events == 0 && l.Spans.Count == 1, "튐으로는 안 잡히는 3% 손실을 한 건으로 기록한다");
            Check(l.Spans.Count == 1 && l.Spans[0].Cat == Category.Beyond && Math.Abs(l.Spans[0].Pct - 3) < 0.5, "앞 구간이 멀쩡하면 통신사 너머, 비율은 약 3%");
            l = Leak(300, 17, near: true);
            Check(l.Spans.Count == 1 && l.Spans[0].Cat == Category.Local, "공유기 핑도 같이 빠지면 PC~공유기");
            l = Leak(300, 17, deaf: 25);
            Check(l.Spans.Count == 1 && l.Spans[0].Cat == Category.Beyond && l.Spans[0].HopDrops, "평소에도 핑을 4% 버리던 통신사 장비 탓을 하지 않는다");
            l = new Line();
            l.Calm(20);
            for (int i = 0; i < 3600; i++) l.Step(i % 33 == 4 ? Lost : 0, i % 33 == 12 ? Lost : 0, i % 33 == 20 ? Lost : 0, i % 33 == 28 ? Lost : 0);
            l.Calm(120);
            Check(l.Spans.Count >= 5 && l.Spans.All(s => s.Cat == Category.Local), "켤 때부터 와이파이가 나빴으면 몇 시간이 지나도 PC~공유기로 본다");
            l = new Line();
            l.Calm(20);
            for (int i = 0; i < 300; i++) l.Step(0, i % 4 == 0 ? Lost : 0, i % 34 == 5 ? Lost : 0, i % 34 == 22 ? Lost : 0);
            l.Calm(120);
            Check(l.Spans.Count == 1 && l.Spans[0].Cat == Category.Beyond, "통신사 장비가 외부보다 훨씬 많이 빠지면 그 장비가 버린 것이다");
            Check(Leak(300, 17, both: false).Spans.Count == 0, "서버 한 곳만 빠지는 것은 회선 문제가 아니다");
            l = new Line();
            l.Calm(60);
            for (int i = 1; i <= 600; i++) l.Step(0, 0, i % 20 == 0 ? Lost : 0, i == 310 ? Lost : 0);
            Check(l.Spans.Count == 0 && !l.Loss.Open, "한 곳이 계속 버리는 동안 다른 곳이 한 번 빠져도 마찬가지다");
            Check(Leak(3600, 300).Spans.Count == 0, "5분에 한 번쯤은 정상이다");
            Check(Leak(1500, 17).Spans.Count == 3, "오래 이어지면 10분마다 끊어 적는다");
            Check(Leak(9000, 125, intervalMs: 200).Spans.Count == 0, "0.2초마다 재면 0.4%쯤 빠지는 것은 흔하다");
            Check(Leak(3000, 17, intervalMs: 200).Spans.Count == 1, "0.2초마다 재도 3% 손실은 찾는다");
            Check(Leak(360, 10, intervalMs: 10000).Spans.Count >= 1, "10초마다 재도 5% 손실은 찾는다");
        }

        static void Traffic()
        {
            Console.WriteLine("이 PC 사용량의 무죄 판단");
            var r = new TrafficRecord();
            Check(r.CalmPct(1000) < 0, "겪어 본 적이 없으면 판단하지 않는다");
            for (int i = 0; i < 100; i++) r.Add(i, 1000, i % 10 == 0);
            Check(r.CalmPct(1000) == 90 && r.CalmPct(1100) == 90, "같은 양을 쓰는 동안 90%가 멀쩡했다");
            Check(r.CalmPct(5000) < 0, "훨씬 많이 쓴 것까지 봐주지는 않는다");
        }

        static void Causes()
        {
            Console.WriteLine("원인 고르기");
            bool muted = false;
            Func<Category, double, double, TrafficRecord, SpikeEvent> make = (cat, up, cpu, record) =>
            {
                var e = new SpikeEvent { Start = new DateTime(2026, 1, 1), Seconds = 3, Cat = cat, MaxUp = up, MaxCpu = cpu };
                Explainer.Explain(e, new SpikeContext { Targets = new Target[0], Up = record, Down = new TrafficRecord(), GatewayMuted = muted });
                return e;
            };
            var calm = new TrafficRecord();
            for (int i = 0; i < 100; i++) calm.Add(i, 900, false);
            Check(make(Category.Local, 900, 10, new TrafficRecord()).Kind == SpikeKinds.Upload, "업로드가 많았으면 업로드를 의심한다");
            Check(make(Category.Local, 900, 10, calm).Kind == SpikeKinds.Local, "그만큼 올려도 늘 멀쩡했으면 업로드 탓을 하지 않는다");
            Check(make(Category.Beyond, 900, 95, new TrafficRecord()).Kind == SpikeKinds.Beyond, "공유기와 통신사 구간이 멀쩡하면 이 PC의 업로드나 CPU 탓이 아니다");
            Check(make(Category.Local, 0, 95, new TrafficRecord()).Kind == SpikeKinds.Cpu, "공유기 핑부터 늘고 CPU가 꽉 찼으면 CPU");
            Check(make(Category.Line, 0, 95, new TrafficRecord()).Kind == SpikeKinds.Home, "공유기 핑이 멀쩡하면 CPU 탓이 아니다");
            muted = true;
            Check(make(Category.Line, 0, 95, new TrafficRecord()).Kind == SpikeKinds.Cpu, "공유기를 재지 못하면 CPU를 후보에서 빼지 않는다");

            muted = false;
            SpikeEvent mine = make(Category.Line, 900, 0, new TrafficRecord()), other = make(Category.Line, 0, 0, new TrafficRecord());
            Func<IEnumerable<SpikeEvent>, OwnCause> cause = list => OwnCause.Of(
                list.GroupBy(e => e.Kind).Select(g => new KeyValuePair<string, int>(g.Key, g.Count())).OrderByDescending(kv => kv.Value).ToList(), list.ToList());
            Func<int, int, OwnCause> top = (up, home) => cause(Enumerable.Repeat(mine, up).Concat(Enumerable.Repeat(other, home)));
            Check(mine.Cat == other.Cat && top(3, 2) != null && top(3, 2).Kind == SpikeKinds.Upload && top(3, 2).Advice.Contains("멈추세요"),
                "이 PC의 업로드로 튄 것이 가장 많으면 '집 회선'보다 그 이유와 조치를 앞세운다");
            Check(top(2, 3) == null && top(2, 2) == null && top(0, 2) == null, "다른 기기나 통신사 쪽이 더 많거나 같으면 이 PC 탓이라고 하지 않는다");
            Func<string, SpikeEvent> by = name =>
            {
                var e = new SpikeEvent { Cat = Category.Line, MaxUp = 900, TopUpName = name };
                Explainer.Explain(e, new SpikeContext { Targets = new Target[0], Up = new TrafficRecord(), Down = new TrafficRecord() });
                return e;
            };
            Check(cause(new[] { by("OneDrive"), by("OneDrive"), by("chrome") }).Advice.Contains("OneDrive"), "조치는 가장 자주 의심된 프로그램으로 말한다");
            SpikeEvent late = make(Category.Beyond, 0, 0, new TrafficRecord()), lossy = new SpikeEvent { Cat = Category.Beyond, Kind = SpikeKinds.Loss };
            Check(cause(Enumerable.Repeat(mine, 4).Concat(new[] { late, late, late, lossy, lossy, lossy })) == null, "통신사 너머가 늦어짐과 손실로 나뉘어 있어도 합쳐서 더 많으면 이 PC 탓이라고 하지 않는다");
        }

        static RouteHop[] Route(params double[] rtts)
        {
            return rtts.Select((r, i) => new RouteHop
            {
                Ttl = i + 1, Rtt = r, Address = double.IsNaN(r) ? null : IPAddress.Parse("10.0.0." + (i + 1)), Reached = i == rtts.Length - 1,
            }).ToArray();
        }

        static string IspHops(string gateway, params string[] hops)
        {
            RouteHop[] route = hops.Select((s, i) =>
            {
                string[] f = s.Split(' ');
                return f.Length < 2 ? new RouteHop { Ttl = i + 1 } : new RouteHop { Ttl = i + 1, Address = IPAddress.Parse(f[0]), Rtt = double.Parse(f[1]), Reached = i == hops.Length - 1 };
            }).ToArray();
            return string.Join(",", Checks.AfterLine(route, IPAddress.Parse(gateway)).Select(h => h.Ttl));
        }

        static void Isp()
        {
            Console.WriteLine("통신사 첫 구간 고르기");
            Check(IspHops("192.168.0.1", "192.168.0.1 0", "203.0.113.1 2", "203.0.113.9 3", "8.8.8.8 40") == "2,3", "보통은 공유기 다음에 나오는 공인 IP 장비");
            Check(IspHops("192.168.0.1", "192.168.0.1 0", "203.0.113.1 0", "203.0.113.9 3", "203.0.113.17 0", "10.0.0.2 1", "8.8.8.8 40") == "3,5",
                "공유기만큼 가까운 공인 IP 장비는 회선 앞에 있어서 건너뛴다");
            Check(IspHops("192.168.0.1", "192.168.0.1 1", "172.30.1.254 5", "-", "203.0.113.9 6", "8.8.8.8 40") == "4", "공유기가 두 대면 둘째 공유기를 통신사로 보지 않는다");
            Check(IspHops("192.168.0.1", "-", "-", "8.8.8.8 40") == "", "답하는 장비가 없으면 없다고 한다");
        }

        static void Routes()
        {
            Console.WriteLine("지연이 시작된 구간");
            RouteHop[] usual = Route(1, 2, 4, Lost, 8, 40);
            Check(RouteWatch.DelayStart(usual, Route(1, 2, 90, Lost, 95, 128), 20) == 3, "그 뒤로 계속 느려진 첫 구간을 고른다");
            Check(RouteWatch.DelayStart(usual, Route(1, 80, 4, Lost, 95, 128), 20) == 5, "중간 장비 하나만 느린 것은 시작점이 아니다");
            Check(RouteWatch.DelayStart(usual, Route(1, 2, 90, Lost, 8, 41), 20) == 0, "목적지가 멀쩡하면 말하지 않는다");
            Check(RouteWatch.Describe(usual, Route(1, 2, 4, 50, 95, 128), 20) == "5번째 구간(10.0.0.5)부터 늘었어요 (8ms→95ms) · 3번째 구간(10.0.0.3)까지는 평소대로",
                "평소값을 모르는 구간은 평소대로라고 하지 않는다");
            var w = new RouteWatch();
            IPAddress other = IPAddress.Parse("8.8.8.8"), end = usual.Last().Address;
            w.Reset(other, RouteWatch.Pack(usual));
            Check(RouteWatch.Pack(w.Usual()) == RouteWatch.Pack(usual) && w.Dest.Equals(end), "기록 파일에 적었다 읽어도 같고, 재던 서버를 이어서 잰다");
            w.Reset(other, "");
            Check(w.Learned == 0 && w.Dest.Equals(other), "서버를 바꾸면 예전 서버까지의 경로와 비교하지 않는다");
            RouteHop[] cut = Route(1, 2);
            cut[1].Reached = false;
            Check(RouteWatch.Describe(usual, cut, 20).StartsWith("2번째 구간(10.0.0.2)까지만", StringComparison.Ordinal), "끊겼으면 어디까지 닿았는지 말한다");
        }

        static void Files()
        {
            Console.WriteLine("기록 파일");
            var e = new SpikeEvent { Start = new DateTime(2026, 3, 4, 5, 6, 7), Seconds = 12, Cat = Category.Line, PeakExt = 220, PeakExcess = 180, Kind = SpikeKinds.Home, Headline = "이 PC는 조용함 · 다른 기기나 통신사 쪽" };
            e.Facts.Add(new[] { "판단", "공유기는 멀쩡하고: 통신사 첫 구간부터" });
            var gone = new SpikeEvent { Start = new DateTime(2026, 3, 4, 6, 0, 0), Seconds = 3, Cat = Category.Local, Kind = SpikeKinds.Link, Headline = "랜선 연결이 끊겼어요" };
            var leak = new SpikeEvent { Start = new DateTime(2026, 3, 5, 6, 0, 0), Seconds = 90, Cat = Category.Beyond, IsLoss = true, LossPct = 3.4, Kind = SpikeKinds.Loss, Headline = "패킷이 띄엄띄엄 빠져요" };
            string text = SessionLog.Text(e) + SessionLog.Text(gone) + SessionLog.Text(leak);
            List<SpikeEvent> back = PastLog.Parse(Lines(text), new DateTime(2026, 3, 4));
            Check(back.Count == 3 && string.Concat(back.Select(SessionLog.Text)) == text, "events.txt에 적은 것을 그대로 다시 읽는다");

            back = PastLog.Parse(new[]
            {
                "[23:59:50] 4초 · PC~공유기 · 이 PC 업로드 919KB/s · 주로 ssh", "    핑 (평소→최대): 공유기 6→50ms · 통신사 7→86ms · 8.8.8.8 46→128ms · 1.1.1.1 15→95ms",
                "[00:00:20] 1초 · 통신사 너머 · 집 밖 경로 문제 · 집에서는 못 고쳐요", "[엉뚱한 줄]",
            }, new DateTime(2026, 10, 30, 22, 0, 0));
            Check(back.Count == 2 && back[1].Start == new DateTime(2026, 10, 31, 0, 0, 20), "날짜가 없는 예전 기록은 자정을 넘기면 다음 날로 센다");
            Check(back.Count == 2 && back[0].Kind == SpikeKinds.Upload && back[0].PeakExt == 128 && back[0].PeakExcess == 82, "예전 기록에서 이유와 최대 핑을 되찾는다");

            var s = new HistorySlot { Start = new DateTime(2026, 1, 2, 3, 40, 0), Seconds = 600, Ping = 10, P95 = 14, Max = 230, Sent = 1200, Lost = 3, Spikes = 2, SpikeSec = 9, Net = "ab12cd34", Usual = "gw=2;8.8.8.8=41" };
            s.CatSec[1] = 9;
            HistorySlot t = HistorySlot.Parse(s.ToLine());
            Check(t != null && t.ToLine() == s.ToLine() && t.UsualOf("8.8.8.8") == 41 && double.IsNaN(t.UsualOf("1.1.1.1")), "history.csv의 한 줄을 그대로 다시 읽는다");
            Check(HistorySlot.Parse("시각,감시초") == null && HistorySlot.Parse("") == null, "머리글과 깨진 줄은 건너뛴다");

            // 구간 칸이 생기기 전의 samples.csv: 5분 조용하다가 1분 동안 집 회선이 밀린다.
            var csv = new List<string> { "시각,공유기ms,통신사ms,8.8.8.8ms,1.1.1.1ms,업로드KBps,다운로드KBps,CPU%,튐" };
            for (int i = 0; i < 420; i++)
            {
                bool hot = i >= 300 && i < 360;
                csv.Add(new DateTime(2026, 1, 1, 9, 5, 0).AddSeconds(i).ToString("yyyy-MM-dd HH:mm:ss") + ",2," + (hot ? "90,130,95" : "6,41,10") + ",0,0,5,");
            }
            List<HistorySlot> slots = LogImport.Session(csv, 40);
            Check(slots.Count == 2 && slots.Sum(x => x.Spikes) == 1 && slots.Sum(x => x.CatSec[(int)Category.Line]) == 60 && slots.Sum(x => x.Seconds) == 410,
                "예전 감시 기록을 10분 칸으로 되살린다");
            // 한 시간 자다 깬 직후 몇 초는 핑이 전부 손실로 남아 있다.
            for (int i = 0; i < 60; i++)
                csv.Add(new DateTime(2026, 1, 1, 10, 15, 0).AddSeconds(i).ToString("yyyy-MM-dd HH:mm:ss") + (i < 8 ? ",,,,,0,0,5," : ",2,6,41,10,0,0,5,"));
            Check(LogImport.Session(csv, 40).Sum(x => x.Spikes) == 1, "자다 깬 직후의 손실을 튐으로 되살리지 않는다");
        }

        static string[] Lines(string text)
        {
            return text.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
        }

        static int Main()
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Congestion();
            Boundaries();
            Silence();
            Losses();
            Traffic();
            Causes();
            Isp();
            Routes();
            Files();
            Console.WriteLine(failed == 0 ? "모두 통과" : failed + "개 실패");
            return failed == 0 ? 0 : 1;
        }
    }
}
