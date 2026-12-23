using System;
using System.Collections.Generic;

namespace PingWatch
{
    // 판정만 하는 부분. 핑을 보내거나 화면을 건드리지 않아서, 기록 파일의 값을 다시 넣으면 같은 판정이 나온다
    // (지난 기록 가져오기와 tests 폴더가 그렇게 쓴다).

    // 대상 하나의 최근 10분: '평소값'과 손실률.
    // 평소값은 작은 쪽에서 25% 지점의 값이다. 중앙값이면 혼잡이 1분만 이어져도 그 값이 평소가 되어 버려서, 튀는 중인데 조용하다고 하고
    // 공유기나 집 회선의 지연을 못 알아봐 통신사 너머 탓을 하게 된다. 하위 25%는 10분 가운데 7분 넘게 이어진 변화만 따라간다.
    sealed class RecentWindow
    {
        const int SpanMs = 10 * 60 * 1000;
        const int Top = 1001;            // 응답 제한 시간(1000ms)보다 큰 값은 이 칸에 모은다

        readonly short[] rtts;           // 최근 응답 시간. 손실은 넣지 않는다: 오래 끊겨 있어도 그 전의 평소값을 잊지 않게
        readonly int[] hist = new int[Top + 1];
        int rttNext, rttCount;
        readonly bool[] lost;
        int lostNext, lostFilled, lostCount;
        int seedAt, seedLeft;            // 지난 기록에서 가져온 평소값과 남은 무게(샘플 수)
        readonly int[] floors = new int[36];   // 10분마다의 최솟값, 최근 6시간. None = 아직 없음
        int floorAt, floorFill;
        const int None = int.MaxValue;

        public RecentWindow(int intervalMs)
        {
            int n = Math.Max(60, Math.Min(3000, SpanMs / Math.Max(1, intervalMs)));
            rtts = new short[n];
            lost = new bool[n];
            Clear();
        }

        // 평소값을 정하는 데 쓰는 샘플 수 (지난 기록에서 가져온 무게 포함).
        public int Count { get { return rttCount + seedLeft; } }

        // 실제로 받은 응답의 수.
        public int Samples { get { return rttCount; } }

        public double LossPct { get { return lostFilled > 0 ? 100.0 * lostCount / lostFilled : 0; } }

        // 이 연결에서 나올 수 있는 가장 빠른 응답. 혼잡이 길어져 평소값이 올라가도, 가끔은 줄이 비어서 이 값이 나온다.
        // 최근 6시간의 최솟값이라 통신사 경로가 아예 바뀐 것은 6시간 뒤에 새 값이 된다. 응답이 하나도 없으면 NaN.
        public double Floor
        {
            get
            {
                int least = None;
                for (int i = 0; i < floors.Length; i++) least = Math.Min(least, floors[i]);
                return least == None ? double.NaN : least;
            }
        }

        // 앱을 켜자마자 혼잡하면 그 값이 평소가 되므로, 같은 네트워크의 지난 평소값을 먼저 넣어 둔다.
        // 무게가 창의 1/4이라, 경로가 정말 바뀌었으면 평소와 똑같이 7분쯤 뒤에 새 값을 따라간다.
        public void Seed(double level)
        {
            if (Count > 0 || double.IsNaN(level)) return;
            seedAt = Slot(level);
            seedLeft = rtts.Length / 4;
            hist[seedAt] += seedLeft;
            floors[floorAt] = seedAt;
        }

        // NaN = 손실
        public void Add(double rtt)
        {
            bool miss = double.IsNaN(rtt);
            if (lostFilled == lost.Length)
            {
                if (lost[lostNext]) lostCount--;
            }
            else lostFilled++;
            lost[lostNext] = miss;
            if (miss) lostCount++;
            lostNext = (lostNext + 1) % lost.Length;
            if (miss) return;

            if (rttCount == rtts.Length) hist[rtts[rttNext]]--;
            else rttCount++;
            int v = Slot(rtt);
            rtts[rttNext] = (short)v;
            rttNext = (rttNext + 1) % rtts.Length;
            hist[v]++;
            if (floorFill == rtts.Length)
            {
                floorFill = 0;
                floorAt = (floorAt + 1) % floors.Length;
                floors[floorAt] = None;
            }
            floorFill++;
            floors[floorAt] = Math.Min(floors[floorAt], v);
            // 창이 실제 샘플로 차는 만큼 지난 기록의 무게를 덜어 낸다.
            if (seedLeft > 0 && rttCount + seedLeft > rtts.Length)
            {
                seedLeft--;
                hist[seedAt]--;
            }
        }

        public void Clear()
        {
            Array.Clear(hist, 0, hist.Length);
            rttNext = rttCount = lostNext = lostFilled = lostCount = seedLeft = floorAt = floorFill = 0;
            for (int i = 0; i < floors.Length; i++) floors[i] = None;
        }

        // 평소값(ms). 응답이 하나도 없으면 NaN.
        public double Level { get { return Quartile(seedLeft); } }

        // 지난 기록에서 가져온 것을 뺀, 실제로 잰 값만의 평소값. 기록에는 이것을 적는다: 가져온 값을 다시 적으면 예전 평소값이 영영 남는다.
        public double Measured { get { return Quartile(0); } }

        double Quartile(int seeded)
        {
            int n = rttCount + seeded;
            if (n == 0) return double.NaN;
            int k = n / 4, seen = 0;
            for (int i = 0; i <= Top; i++)
            {
                seen += hist[i] - (i == seedAt ? seedLeft - seeded : 0);
                if (seen > k) return i;
            }
            return Top;
        }

        static int Slot(double ms)
        {
            return ms <= 0 ? 0 : ms >= Top ? Top : (int)ms;
        }
    }

    // 샘플 하나의 판정.
    struct Verdict
    {
        public bool Active;     // 기준값이 잡힌 외부 서버가 하나라도 있다
        public bool Spike;      // 튄 샘플
        public bool AllLost;    // 외부가 전부 응답하지 않았다
        public bool Ended;      // 열려 있던 튐이 이 샘플로 끝났다
        public Category Cat;    // 튄 샘플이면 지연이 시작된 구간
    }

    // 튐 판정. 게임에 영향을 주는 건 외부까지의 지연이라, 외부가 전부 평소보다 SpikeMs 넘게 늘었을 때만 튐으로 본다.
    // 외부를 여러 곳 두는 건 서버 한 곳이 핑을 후순위로 처리해서 생기는 가짜 튐을 거르기 위해서.
    sealed class SpikeJudge
    {
        public const int WarmupSamples = 10;   // 응답을 이만큼 받기 전에는 판정하지 않는다
        const double KeepRatio = 0.6;          // 열린 튐은 늘어난 폭이 기준의 60% 아래로 내려와야 가라앉은 것이다 (기준 언저리를 오르내릴 때 잘게 쪼개지지 않게)
        const double QuietMs = 5000;           // 이만큼 조용해야 한 번의 튐이 끝난 것
        const int MuteAfter = 10;              // (다른) 외부 서버는 응답하는데 이 대상만 이만큼 연달아 응답이 없으면 회선이 아니라 그 대상이 멈춘 것으로 본다

        readonly double spikeMs, localMinMs;
        readonly int quietSamples;
        bool open;
        int quiet;

        public SpikeJudge(int spikeMs, int intervalMs)
        {
            this.spikeMs = spikeMs;
            // 공유기·통신사 구간은 평소 몇 ms라서 외부와 같은 기준을 쓰면, 랜카드나 케이블 문제로 생기는 10~40ms 흔들림을 놓치고 통신사 탓을 하게 된다.
            localMinMs = Math.Max(10, spikeMs / 4.0);
            quietSamples = Math.Max(3, (int)Math.Ceiling(QuietMs / intervalMs));
        }

        public bool Open { get { return open; } }

        // 대상 하나의 새 값을 넣는다 (NaN = 손실). 판정보다 먼저 부른다.
        public static void Feed(Target t, double rtt)
        {
            double prev = t.Rtt;
            t.Sent++;
            t.Rtt = rtt;
            t.Spike = false;
            t.Usual = t.Recent.Level;   // 이번 값을 넣기 전의 평소값
            // 지난 평소값이 있어도 지금 연결에서 한 번은 응답해야 판정한다: 핑을 막는 망(VPN, 회사)에서 켜면 끝나지 않는 튐이 된다.
            t.Excess = t.Recent.Count < WarmupSamples || (!t.Replied && double.IsNaN(rtt)) ? double.NaN
                : double.IsNaN(rtt) ? double.PositiveInfinity : rtt - t.Usual;
            t.Recent.Add(rtt);
            if (double.IsNaN(rtt))
            {
                t.Lost++;
                return;
            }
            if (!double.IsNaN(prev)) t.Jitter += (Math.Abs(rtt - prev) - t.Jitter) / 16;
            if (t.Replies == 0 || rtt > t.MaxRtt) t.MaxRtt = rtt;
            t.Replies++;
            t.Hist[Math.Max(0, Math.Min(t.Hist.Length - 1, (int)rtt))]++;
        }

        // 판정은 기준값이 잡힌 외부 서버로만 한다: 핑을 막아 둔 서버(게임 서버가 흔히 그렇다)가 섞여 있어도
        // 그 서버가 영원히 '튐 아님'으로 남아 전체 판정을 막지 않게.
        // ignore: 절전에서 막 깨어난 때처럼 튀어도 튐으로 치지 않을 때.
        public Verdict Judge(Target gw, Target hop, Target[] exts, bool ignore)
        {
            var v = new Verdict();
            double least = double.PositiveInfinity;   // 외부가 '전부' 이만큼은 늘었다
            bool replied = false;
            for (int i = 0; i < exts.Length; i++)
            {
                Target t = exts[i];
                if (!double.IsNaN(t.Rtt)) replied = true;
                if (double.IsNaN(t.Excess)) continue;
                v.Active = true;
                t.Spike = t.Excess > spikeMs;
                if (t.Excess < least) least = t.Excess;
            }
            TrackMute(gw, replied);
            TrackMute(hop, replied);
            foreach (Target t in exts) TrackMute(t, replied);

            v.Spike = v.Active && !ignore && least > (open ? spikeMs * KeepRatio : spikeMs);
            if (v.Spike)
            {
                v.AllLost = double.IsPositiveInfinity(least);
                v.Cat = Locate(gw, hop, least, v.AllLost);
                open = true;
                quiet = 0;
            }
            else if (open && ++quiet >= quietSamples)
            {
                open = false;
                v.Ended = true;
            }
            return v;
        }

        // 감시를 끊을 때 (연결이 없어졌거나 멈출 때).
        public void Close()
        {
            open = false;
        }

        // 평소값이 이 연결에서 나올 수 있는 가장 빠른 응답보다 얼마나 높은지. 모르면 NaN.
        public static double Lift(Target t)
        {
            return t.Recent.Count >= WarmupSamples ? t.Recent.Level - t.Recent.Floor : double.NaN;
        }

        // 혼잡이 오래 이어져 외부의 평소값이 모두 올라가 있으면 그 폭, 아니면 0. 이때는 튐으로 잡히지 않지만 조용한 것도 아니다.
        public static double Lifted(Target[] exts, int spikeMs)
        {
            double least = double.PositiveInfinity;
            foreach (Target t in exts)
            {
                if (!Answering(t)) continue;   // 답하지 않는 서버의 평소값은 예전 것이라 '올라가 있지 않다'는 증거가 못 된다
                double lift = Lift(t);
                if (lift < least) least = lift;
            }
            return double.IsPositiveInfinity(least) || least < Math.Max(30, spikeMs) ? 0 : least;
        }

        // 대상이 핑에 답하지 않게 된 것은 외부 서버가 하나라도 답할 때만 알 수 있다 (다 같이 끊긴 것과 구분).
        static void TrackMute(Target t, bool externalReplied)
        {
            if (t == null) return;
            if (!double.IsNaN(t.Rtt)) t.Silent = 0;
            else if (externalReplied) t.Silent++;
        }

        // 지금 답하고 있는 대상인지. 처음부터 핑을 막아 두었거나 도중에 멈춘 서버의 무응답은 회선의 손실이 아니다.
        public static bool Answering(Target t)
        {
            return t.Replied && t.Silent < MuteAfter;
        }

        // 지금 믿고 쓸 수 있게 재고 있는 구간인지.
        public static bool Measured(Target t)
        {
            return t != null && Answering(t) && t.Recent.Count >= WarmupSamples;
        }

        // 앞 구간에서 생긴 지연은 뒤 구간에 그대로 얹히므로, 외부가 늘어난 폭의 절반 이상을 이미 보여 주는 가장 앞 구간을 원인으로 본다.
        // 공유기가 우연히 10ms 흔들린 걸 외부 +150ms의 원인으로 몰지 않기 위해서.
        Category Locate(Target gw, Target hop, double extExcess, bool extLost)
        {
            double need = extLost ? localMinMs : Math.Max(localMinMs, 0.5 * extExcess);
            if (Raised(gw, need, extLost)) return Category.Local;
            if (!Measured(hop)) return Category.Remote;
            return Raised(hop, need, extLost) ? Category.Line : Category.Beyond;
        }

        // 공유기·통신사 핑 손실은 외부도 같이 끊겼을 때만 인정한다: 장비가 자기 앞 핑을 버리는 건 흔하다.
        static bool Raised(Target t, double need, bool extLost)
        {
            if (!Measured(t) || double.IsNaN(t.Excess)) return false;
            t.Spike = double.IsPositiveInfinity(t.Excess) ? extLost : t.Excess >= need;
            return t.Spike;
        }
    }

    // 띄엄띄엄 빠진 구간 하나.
    sealed class LossSpan
    {
        public DateTime Start, Last;
        public double Seconds;
        public int Sent, Lost;         // 외부로 보낸 핑과 응답 없는 핑
        public int GwSent, GwLost, HopSent, HopLost;
        public double GwUsual, HopUsual;   // 외부가 멀쩡할 때도 그 장비가 자기 앞 핑을 버리던 비율(%)

        public double Pct { get { return Sent > 0 ? 100.0 * Lost / Sent : 0; } }

        public Category Cat
        {
            get
            {
                if (Shares(GwSent, GwLost, GwUsual)) return Category.Local;
                if (HopSent == 0) return Category.Remote;
                return Shares(HopSent, HopLost, HopUsual) ? Category.Line : Category.Beyond;
            }
        }

        // 앞 구간이 외부 손실의 절반은 보여 주어야 거기서 빠진 것으로 본다. 한 번 빠진 것은 우연일 수 있다.
        // 장비가 평소에도 버리는 만큼은 뺀다. 외부로 가는 패킷도 앞 구간을 지나므로, 앞 구간만 훨씬 많이 빠졌다면 그것도 길이 아니라 장비가 버린 것이다.
        bool Shares(int sent, int lost, double usual)
        {
            if (lost < 2) return false;
            double rate = 100.0 * lost / sent - usual;
            return rate >= 0.5 * Pct && rate <= 3 * Pct;
        }

        // 공유기나 통신사 장비의 핑도 빠졌지만, 길이 아니라 그 장비가 버린 것으로 보고 뺐다.
        public bool GwDrops { get { return Dropped(GwSent, GwLost, GwUsual); } }
        public bool HopDrops { get { return Dropped(HopSent, HopLost, HopUsual); } }

        bool Dropped(int sent, int lost, double usual)
        {
            return lost >= 2 && 100.0 * lost / sent >= 0.5 * Pct && !Shares(sent, lost, usual);
        }
    }

    // 튐으로 안 잡히는 패킷 손실. 외부 서버 전부가 같은 순간에 빠지지는 않아서 튐 판정에는 걸리지 않지만, 게임에서는 순간이동이나 씹힘으로 느껴진다.
    // 서로 다른 외부 서버가 함께 빠질 때만 센다: 서버 한 곳이 핑을 덜 받아 주는 것은 회선 문제가 아니다.
    sealed class LossWatch
    {
        const int OpenCount = 4;          // 2분 안에 적어도 이만큼, 그리고
        const double OpenShare = 0.0125;  // 보낸 핑의 이만큼은 빠져야 시작한다 (촘촘히 잴수록 어쩌다 빠지는 것도 많다)
        // 장비가 평소에 버리는 비율은 외부가 이만큼 연달아 멀쩡했던 동안에만 배운다. 손실 구간 사이사이의 짧은 틈까지 세면,
        // 처음부터 와이파이가 나쁜 집에서 공유기의 손실을 '원래 그런 장비'로 여기고 통신사 탓을 하게 된다.
        const int CleanRun = 500;
        readonly double windowSec, endSec, maxSec, perServer;

        // 빠진 순간 하나. 합계는 이 샘플을 더하기 전의 값이라, 두 순간의 차이로 그 사이에 보낸 수와 빠진 수를 안다.
        sealed class Mark
        {
            public double At;
            public DateTime Time;
            public bool[] Missed;     // 외부 서버마다 이번에 빠졌는지
            public int[] Before;
        }

        // 지금까지의 합계: 외부 보냄/빠짐, 공유기 보냄/빠짐, 통신사 보냄/빠짐
        readonly int[] sum = new int[6];
        readonly int[] own = new int[6];   // 그 가운데 외부가 오래 멀쩡했던 동안의 것: 장비가 스스로 버리는 비율
        int[] cleanFrom = new int[6];      // 외부가 마지막으로 빠진 직후의 합계
        int clean;                         // 그 뒤로 연달아 멀쩡한 횟수
        int[] lastAfter;
        int servers;                  // 지금 세고 있는 외부 서버의 수
        readonly Queue<Mark> marks = new Queue<Mark>();
        Mark first, last;

        public LossWatch(int intervalMs)
        {
            // 1초보다 드문드문 재면 핑이 같은 수만큼 모이도록 창을 늘린다.
            double scale = Math.Max(1, intervalMs / 1000.0);
            windowSec = 120 * scale;
            endSec = 60 * scale;                   // 이만큼 안 빠지면 끝
            maxSec = Math.Max(600, 2 * endSec);    // 오래 이어지면 10분마다 한 건으로 끊어 적는다
            perServer = windowSec * 1000 / intervalMs;
        }

        public bool Open { get { return first != null; } }
        public DateTime Since { get { return first.Time; } }   // 열려 있는 구간이 시작된 때 (Open일 때만)

        // 샘플 하나. skip: 튀는 중이거나 절전에서 막 깨어나 손실로 세지 않을 때. 끝난 구간이 있으면 돌려준다.
        public LossSpan Add(double at, DateTime now, Target gw, Target hop, Target[] exts, bool skip)
        {
            int sent = 0, missed = 0;
            for (int i = 0; i < exts.Length; i++)
            {
                if (!SpikeJudge.Measured(exts[i])) continue;
                sent++;
                if (double.IsNaN(exts[i].Rtt)) missed++;
            }
            if (!skip)
            {
                servers = sent;
                bool partial = missed > 0 && missed < sent;
                int[] before = partial ? (int[])sum.Clone() : null;
                sum[0] += sent;
                sum[1] += missed;
                Count(gw, 2);
                Count(hop, 4);
                if (missed == 0 && ++clean >= CleanRun)
                {
                    for (int i = 2; i < sum.Length; i++) own[i] += sum[i] - cleanFrom[i];
                    cleanFrom = (int[])sum.Clone();
                }
                if (partial)
                {
                    var m = new Mark { At = at, Time = now, Missed = new bool[exts.Length], Before = before };
                    for (int i = 0; i < exts.Length; i++) m.Missed[i] = SpikeJudge.Measured(exts[i]) && double.IsNaN(exts[i].Rtt);
                    marks.Enqueue(m);
                    last = m;
                    lastAfter = (int[])sum.Clone();
                }
            }
            if (missed > 0)
            {
                clean = 0;
                cleanFrom = (int[])sum.Clone();
            }
            while (marks.Count > 0 && at - marks.Peek().At > windowSec) marks.Dequeue();
            if (first == null)
            {
                if (marks.Count > 0 && Enough(exts.Length)) first = marks.Peek();
                return null;
            }
            return at - last.At >= endSec || last.At - first.At >= maxSec ? Close() : null;
        }

        // 열려 있던 구간을 끝내고 돌려준다. 없으면 null. 모으던 것은 버린다 (연결이 바뀌었으면 앞의 것과 이을 수 없다).
        public LossSpan Close()
        {
            LossSpan s = null;
            if (first != null)
            {
                s = new LossSpan();
                s.Start = first.Time;
                s.Last = last.Time;
                s.Seconds = last.At - first.At;
                s.Sent = lastAfter[0] - first.Before[0];
                s.Lost = lastAfter[1] - first.Before[1];
                s.GwSent = lastAfter[2] - first.Before[2];
                s.GwLost = lastAfter[3] - first.Before[3];
                s.HopSent = lastAfter[4] - first.Before[4];
                s.HopLost = lastAfter[5] - first.Before[5];
                s.GwUsual = own[2] > 0 ? 100.0 * own[3] / own[2] : 0;
                s.HopUsual = own[4] > 0 ? 100.0 * own[5] / own[4] : 0;
            }
            first = null;
            marks.Clear();
            return s;
        }

        void Count(Target t, int slot)
        {
            if (!SpikeJudge.Measured(t)) return;
            sum[slot]++;
            if (double.IsNaN(t.Rtt)) sum[slot + 1]++;
        }

        // 빠진 수가 충분하고, 두 곳 이상이 두 번 이상씩 빠졌는지. 한 곳이 핑을 덜 받아 주는 동안 다른 곳이 어쩌다 한 번 빠진 것은 회선 문제가 아니다.
        bool Enough(int count)
        {
            int total = 0, several = 0;
            for (int i = 0; i < count; i++)
            {
                int n = 0;
                foreach (Mark m in marks) if (m.Missed[i]) n++;
                total += n;
                if (n >= 2) several++;
            }
            return several >= 2 && total >= Math.Max(OpenCount, OpenShare * servers * perServer);
        }
    }

    // 이 PC가 인터넷을 이만큼 쓰는 동안 실제로 튀었는지의 기록 (올리기와 내려받기를 따로 둔다).
    // 같은 양을 써도 대부분 멀쩡했다면 그 사용량은 튐의 원인이 아니다: 회선이 그만큼을 감당한다는 뜻이다.
    sealed class TrafficRecord
    {
        const double FloorKBs = 64;      // 이보다 적은 사용량은 볼 일이 없다
        const int Slots = 64;            // 64KB/s부터 1/4 옥타브마다 한 칸
        const int Enough = 20;           // 이만큼은 겪어 봐야 말할 수 있다
        const double HalveSec = 3600;    // 저녁에 회선이 느려지는 것처럼 사정이 바뀌므로 한 시간마다 옛 기록의 무게를 반으로 줄인다

        readonly int[] calm = new int[Slots], hot = new int[Slots];
        double halvedAt;

        public void Add(double at, double kbs, bool spike)
        {
            if (at - halvedAt >= HalveSec)
            {
                halvedAt = at;
                for (int i = 0; i < Slots; i++)
                {
                    calm[i] /= 2;
                    hot[i] /= 2;
                }
            }
            if (kbs < FloorKBs) return;
            (spike ? hot : calm)[Slot(kbs)]++;
        }

        // 이만큼(조금 적은 것까지) 쓰는 동안 멀쩡했던 비율(%). 겪어 본 적이 적으면 -1.
        public int CalmPct(double kbs)
        {
            int c = 0, h = 0;
            for (int i = Slot(kbs * 0.8); i < Slots; i++)
            {
                c += calm[i];
                h += hot[i];
            }
            return c + h < Enough ? -1 : (int)(100.0 * c / (c + h));
        }

        public void Clear()
        {
            Array.Clear(calm, 0, Slots);
            Array.Clear(hot, 0, Slots);
        }

        static int Slot(double kbs)
        {
            if (kbs <= FloorKBs) return 0;
            return Math.Min(Slots - 1, (int)(4 * Math.Log(kbs / FloorKBs, 2)));
        }
    }
}
