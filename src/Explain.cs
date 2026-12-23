using System;
using System.Collections.Generic;
using System.Linq;

namespace PingWatch
{
    // 원인을 고를 때 튐 자체 말고 더 필요한 것. 엔진이 자기 잠금 아래에서 채워 준다.
    sealed class SpikeContext
    {
        public bool Wireless, Direct, PowerSaving;
        public bool GatewayMuted;          // 공유기가 핑에 답하지 않아 PC~공유기 구간을 따로 재지 못한다
        public string NetUsageNote;        // 프로그램별 인터넷 사용량을 못 잴 때 이유
        public Target[] Targets;
        public TrafficRecord Up, Down;     // 이만큼 쓰는 동안 실제로 튀었는지의 기록
    }

    // 튐 하나의 원인을 고르고, 목록에 보일 한 줄(Headline)과 펼쳤을 때의 근거(Facts)를 만든다.
    // 우선순위: 연결 끊김 > 랜카드 오류 > CPU 과부하 > 이 PC 트래픽 > 윈도우 업데이트 > 지연이 생긴 구간.
    static class Explainer
    {
        const double HeavyUpKBs = 300;     // 게임 자체는 수십 KB/s
        const double HeavyDownKBs = 2048;
        const double UpdateDownKBs = 300;  // 업데이트가 '내려받는 중'이어도 실제로 이만큼은 받고 있어야 원인으로 본다
        const double CpuBusyPct = 90;
        const int ClearedPct = 80;         // 같은 양을 쓰는 동안 이만큼 멀쩡했으면 그 트래픽은 원인이 아니다

        // 공유기를 재지 못한 채로 고른 구간이면 '판단'에 이 말이 들어 있다. 보고서가 이것으로 가려서 '공유기까지는 정상'이라고 하지 않는다.
        public const string MutedMark = "핑에 응답하지 않아서";

        // 이 PC의 트래픽과 업데이트는 지연이 집 안이나 집 회선에서 생겼을 때만 원인으로 본다. 이 PC가 회선을 채워서 늦어졌다면
        // 통신사 첫 구간 핑도 같이 늘었어야 하므로, '통신사 너머'로 판정된 튐의 원인은 아니다.
        // CPU는 공유기 핑부터 늘었을 때만: 이 PC가 바빠서 늦어졌다면 공유기까지의 핑도 늦어진다. 공유기가 핑에 답하지 않으면 그걸 가릴 수 없어서 후보로 남긴다.
        // 랜카드 오류는 패킷을 빠뜨릴 뿐 늦추지는 않으므로, 앞 구간이 멀쩡한 채 늦어지기만 한 튐의 원인은 아니다.
        public static void Explain(SpikeEvent e, SpikeContext c)
        {
            bool home = e.Cat != Category.Beyond;
            bool local = e.Cat == Category.Local || (home && c.GatewayMuted);
            string action = Categories.Advice(e.Cat, c.Wireless);
            int upCalm = home && e.MaxUp >= HeavyUpKBs ? c.Up.CalmPct(e.MaxUp) : -1;
            int downCalm = home && e.MaxDown >= UpdateDownKBs ? c.Down.CalmPct(e.MaxDown) : -1;
            bool up = home && e.MaxUp >= HeavyUpKBs && upCalm < ClearedPct;
            bool down = home && e.MaxDown >= HeavyDownKBs && downCalm < ClearedPct;

            if (e.LinkDown)
            {
                e.Kind = SpikeKinds.Link;
                e.Headline = c.Wireless ? "와이파이 연결이 끊겼어요 · 신호와 공유기 확인" : "랜선 연결이 끊겼어요 · 케이블과 포트 확인";
                action = c.Wireless
                    ? "공유기와 가까운 곳에서 쓰거나 유선으로 연결하세요. 자주 끊기면 무선 랜카드 드라이버를 업데이트하세요."
                    : "랜 케이블을 양쪽 모두 다시 꽂아 보고, 반복되면 케이블과 공유기 포트를 바꿔 보세요. 건드리지 않았는데 끊기면 랜카드 절전이나 드라이버도 의심하세요.";
            }
            else if (e.NicErr > 0 && (home || e.Loss > 0))
            {
                e.Kind = SpikeKinds.NicError;
                e.Headline = "랜카드 오류 패킷 " + e.NicErr + "개 · 케이블/랜카드 의심";
                action = c.Direct
                    ? "랜 케이블을 바꿔 보세요. 그래도 계속되면 랜카드(또는 USB 랜 어댑터) 불량이에요."
                    : "랜 케이블을 바꾸고 공유기의 다른 포트에 꽂아 보세요. 그래도 계속되면 랜카드(또는 USB 랜 어댑터) 불량이에요.";
            }
            else if (e.MaxCpu >= CpuBusyPct && local)
            {
                e.Kind = SpikeKinds.Cpu;
                e.Suspect = e.TopCpuName ?? "";
                e.Headline = "CPU " + e.MaxCpu.ToString("0") + "% 과부하" + (e.Suspect.Length > 0 ? " · 주로 " + e.Suspect : "");
                action = e.Suspect.Length > 0
                    ? "게임 중에는 " + e.Suspect + "을(를) 끄거나, 그 작업이 끝난 뒤에 게임하세요."
                    : "게임 중에는 무거운 프로그램을 끄세요.";
            }
            else if (up || down)
            {
                if (up && down) up = e.MaxUp / HeavyUpKBs >= e.MaxDown / HeavyDownKBs;   // 기준보다 더 많이 넘친 쪽
                string dir = up ? "업로드" : "다운로드";
                e.Kind = up ? SpikeKinds.Upload : SpikeKinds.Download;
                e.Suspect = (up ? e.TopUpName : e.TopDownName) ?? "";
                e.Headline = "이 PC " + dir + " " + Fmt.Rate(up ? e.MaxUp : e.MaxDown) + (e.Suspect.Length > 0 ? " · 주로 " + e.Suspect : "");
                action = e.Suspect.Length > 0
                    ? "게임 중에는 " + e.Suspect + "의 " + dir + "를 멈추세요."
                    : "게임 중에는 클라우드 동기화, 다운로드, 방송 송출을 멈추세요." +
                      (e.NetMeasured ? "" : " 관리자 권한으로 실행하면 어떤 프로그램인지 보여요.");
            }
            else if (home && !string.IsNullOrEmpty(e.DoActive) && e.MaxDown >= UpdateDownKBs && downCalm < ClearedPct)
            {
                e.Kind = SpikeKinds.Update;
                e.Headline = "윈도우 업데이트 다운로드 중";
                action = "설정 > Windows 업데이트 > 고급 옵션 > 사용 시간을 게임하는 시간대로 지정하세요.";
            }
            else if (e.Cat == Category.Local)
            {
                e.Kind = c.Wireless ? SpikeKinds.Wifi : SpikeKinds.Local;
                // 목록에서는 구간 칩이 '어디서'를 이미 말해 주므로, 한 줄 이유는 '왜/무엇을 의심'만 짧게.
                e.Headline = c.Wireless ? "와이파이 구간 · 유선 연결 권장"
                    : c.PowerSaving ? "랜카드 절전 켜짐 · 먼저 끄세요"
                    : c.Direct ? "랜카드·케이블·모뎀·회선 의심" : "랜카드·케이블·공유기 의심";
                if (!c.Wireless && c.PowerSaving)
                    action = c.Direct
                        ? "먼저 점검 결과에 나온 랜카드 절전 기능을 끄세요. 그래도 튀면 랜 케이블을 바꾸고 모뎀을 재부팅해 보세요."
                        : "먼저 점검 결과에 나온 랜카드 절전 기능을 끄세요. 그래도 튀면 랜 케이블과 공유기 포트를 바꾸고 공유기를 재부팅해 보세요.";
            }
            else if (home)
            {
                e.Kind = SpikeKinds.Home;
                e.Headline = c.Direct ? "이 PC는 조용함 · 통신사 쪽" : "이 PC는 조용함 · 다른 기기나 통신사 쪽";
            }
            else
            {
                e.Kind = SpikeKinds.Beyond;
                e.Headline = e.RouteStart > 0 ? e.RouteStart + "번째 구간부터 · 집 밖 경로 문제" : "집 밖 경로 문제 · 집에서는 못 고쳐요";
            }

            e.Facts.Clear();
            e.Facts.Add(new[] { "판단", Why(e.Cat, c) });
            e.Facts.Add(new[] { "핑 (평소→최대)", PingChange(e, c.Targets) });
            if (e.Cats.Count > 1)
            {
                // 한 번의 튐 안에서도 초마다 원인 구간이 다를 수 있어 숨기지 않고 보여준다.
                e.Facts.Add(new[] { "순간별 구간", string.Join(", ",
                    e.Cats.OrderByDescending(kv => kv.Value).Select(kv => Categories.Short(kv.Key) + " " + kv.Value + "회")) });
            }
            if (e.RouteNote != null) e.Facts.Add(new[] { "지연 시작 지점", e.RouteNote });
            if (e.Loss > 0) e.Facts.Add(new[] { "외부 무응답", "외부 서버 응답이 아예 없던 측정이 " + e.Loss + "번 있었어요" });
            string traffic = "업로드 " + Fmt.Rate(e.MaxUp) + " · 다운로드 " + Fmt.Rate(e.MaxDown) + " · CPU " + e.MaxCpu.ToString("0") + "%";
            if (e.Kind != SpikeKinds.Upload && upCalm >= ClearedPct) traffic += Cleared("업로드", upCalm);
            else if (e.Kind != SpikeKinds.Download && e.MaxDown >= HeavyDownKBs && downCalm >= ClearedPct) traffic += Cleared("다운로드", downCalm);
            e.Facts.Add(new[] { "이 PC 전체", traffic });
            e.Facts.Add(new[] { "인터넷 쓴 프로그램", !e.NetMeasured
                ? "알 수 없어요 · " + (c.NetUsageNote ?? "측정 준비 중이었어요")
                : e.TopNet.Count > 0 ? string.Join(", ", e.TopNet) : "눈에 띄게 쓴 프로그램이 없었어요" });
            e.Facts.Add(new[] { "CPU 쓴 프로그램", e.TopCpu.Count > 0 ? string.Join(", ", e.TopCpu) : "5% 넘게 쓴 프로그램이 없었어요" });
            if (e.TopDisk.Count > 0)
                e.Facts.Add(new[] { "디스크 쓴 프로그램", string.Join(", ", e.TopDisk) + " (참고용, 핑과 직접 관련은 적어요)" });
            if (!string.IsNullOrEmpty(e.DoActive)) e.Facts.Add(new[] { "윈도우 업데이트", "내려받는 중 (" + e.DoActive + ")" });
            if (e.NicErr > 0) e.Facts.Add(new[] { "랜카드 오류", e.NicErr + "개" });
            // 게임 모드가 켜진 채로 튀었다면 그 제한으로는 못 막은 튐이라는 뜻이라 같이 보여 준다.
            if (e.GameMode != null) e.Facts.Add(new[] { "게임 모드", e.GameMode });
            if (e.RouteText != null) e.Facts.Add(new[] { "튄 순간 경로", e.RouteText });
            e.Facts.Add(new[] { "조치", action });
        }

        static string Cleared(string dir, int pct)
        {
            return " · 이만큼 " + dir + "하는 동안에도 " + pct + "%는 멀쩡해서 원인에서 뺐어요";
        }

        // 띄엄띄엄 빠진 구간의 기록.
        public static SpikeEvent FromLoss(LossSpan s, SpikeContext c)
        {
            var e = new SpikeEvent();
            e.Start = s.Start;
            e.Last = s.Last;
            e.Seconds = Math.Max(1, (int)Math.Round(s.Seconds));
            e.IsLoss = true;
            e.LossPct = s.Pct;
            e.Loss = s.Lost;
            e.Cat = s.Cat;
            e.Kind = SpikeKinds.Loss;
            e.Headline = "패킷이 띄엄띄엄 빠져요 · 핑 " + s.Sent + "개 중 " + s.Lost + "개";
            string rates = "외부 " + Rate(s.Sent, s.Lost);
            if (s.HopSent > 0) rates = "통신사 " + Rate(s.HopSent, s.HopLost) + " · " + rates;
            if (s.GwSent > 0) rates = (c.Direct ? "첫 구간 " : "공유기 ") + Rate(s.GwSent, s.GwLost) + " · " + rates;
            e.Facts.Add(new[] { "판단", WhyLost(e.Cat, c.Direct, s.GwSent == 0) });
            e.Facts.Add(new[] { "빠진 비율", rates });
            // 비율만 보면 앞 구간에서 빠진 것 같은데 다른 곳을 가리킬 때는 까닭을 적는다.
            string front = c.Direct ? "첫 구간 장비" : "공유기";
            string drops = s.GwDrops && s.HopDrops ? front + "와 통신사 장비" : s.GwDrops ? front : s.HopDrops ? "통신사 장비" : null;
            if (drops != null) e.Facts.Add(new[] { "뺀 구간", drops + "의 손실은 외부로 가는 길이 아니라, 그 장비가 자기에게 온 핑을 버린 것으로 보고 뺐어요" });
            e.Facts.Add(new[] { "게임에서는", "핑 숫자는 멀쩡해 보여도 캐릭터가 순간이동하거나 입력이 씹혀요" });
            e.Facts.Add(new[] { "조치", Categories.Advice(e.Cat, c.Wireless) });
            return e;
        }

        // unmeasured: 공유기가 핑에 답하지 않아 그 구간을 재지 못했다. 재지 못한 곳을 멀쩡하다고 하지 않는다.
        static string WhyLost(Category cat, bool direct, bool unmeasured)
        {
            switch (cat)
            {
                case Category.Local:
                    return direct ? "통신사 첫 장비까지의 핑도 비슷한 비율로 빠졌어요. 내 PC, 모뎀, 집 회선 사이에서 빠지는 거예요."
                        : "공유기까지의 핑도 비슷한 비율로 빠졌어요. 내 PC와 공유기 사이에서 빠지는 거예요.";
                case Category.Line:
                    return unmeasured ? "통신사 첫 구간까지의 핑도 비슷한 비율로 빠졌어요. 공유기가 " + MutedMark + " 내 PC~공유기인지 집 회선인지는 구분하지 못해요."
                        : direct ? "통신사 첫 장비까지는 멀쩡하고 그다음 통신사 구간부터 빠졌어요. 통신사 망에서 빠지는 거예요."
                        : "공유기까지는 멀쩡하고 통신사 첫 구간부터 빠졌어요. 집 인터넷 회선에서 빠지는 거예요.";
                case Category.Beyond:
                    return "통신사 첫 구간까지는 멀쩡하고 그 너머에서 빠졌어요.";
                default:
                    return unmeasured ? "외부로 가는 길에서 빠졌어요. 공유기와 통신사 구간이 " + MutedMark + " 어디서 빠지는지는 구분하지 못해요."
                        : (direct ? "첫 구간" : "공유기") + "까지는 멀쩡한데 외부로 가는 길에서 빠졌어요. 통신사 구간을 못 재서 어디서 빠지는지는 구분하지 못해요.";
            }
        }

        static string Rate(int sent, int lost)
        {
            return (sent > 0 ? 100.0 * lost / sent : 0).ToString("0.0", Fmt.Inv) + "% (" + lost + "/" + sent + ")";
        }

        // 어떤 근거로 이 구간을 골랐는지. 공유기를 재지 못하는데 '공유기는 멀쩡하다'고 하지 않는다.
        static string Why(Category cat, SpikeContext c)
        {
            if (!c.GatewayMuted || cat == Category.Local || cat == Category.Beyond) return Categories.Why(cat);
            return cat == Category.Line
                ? "통신사 첫 구간까지의 핑부터 늘었어요. 공유기가 " + MutedMark + " 내 PC~공유기인지 집 회선인지는 구분하지 못해요."
                : "외부 서버까지의 핑이 늘었어요. 공유기와 통신사 구간이 " + MutedMark + " 어디서 늘었는지는 구분하지 못해요.";
        }

        static string PingChange(SpikeEvent e, Target[] targets)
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
    }
}
