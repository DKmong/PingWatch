using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace PingWatch
{
    // 보고서에 들어갈 것. 화면 스레드가 채우고, 만드는 일은 스레드 풀에서 한다.
    sealed class ReportData
    {
        public DateTime From, To;
        public HistorySlot[] Slots;
        public List<SpikeEvent> Events;        // 시간순
        public RouteHop[] UsualRoute;
        public string[] Targets;               // 외부 기준 서버
        public string IspHop;                  // 통신사 첫 장비의 주소 (못 찾았으면 null)
        public bool NoRouter;                  // 공유기 없이 통신사에 바로 연결된 PC
        public bool Connected;                 // 지금 연결돼 있어서 아래 세 가지를 안다
        public bool Wireless;
        public long LinkMbps;
        public string Adapter;
        public int SpikeMs, IntervalMs;
        public LineTestResult Line;            // 이번 실행에서 한 회선 검사 (없으면 null)

        // Report가 기록을 보고 채운다.
        public int PublicFrom;                 // 처음 나오는 공인 주소의 구간 번호
        public bool GatewayMuted;              // 공유기를 재지 못한 채로 적힌 기록이 절반을 넘어 '공유기까지는 정상'이라고 할 수 없다
        public bool NearMuted;                 // '통신사 너머'를 뺀 기록만으로 보았을 때 (구간 표의 판정 근거에 쓴다)
    }

    // 통신사에 AS를 요청할 때 첨부하는 보고서. 브라우저로 열고 인쇄할 수 있는 HTML 파일 하나로 만든다.
    // 이 PC의 이름, 사설 IP, MAC 주소, 프로그램 이름은 넣지 않는다. 통신사 장비의 주소는 점검에 필요하므로 넣고, 문서에 그 사실을 적는다.
    static class Report
    {
        const int MaxRows = 60, MaxLossRows = 15;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly Regex StartPoint = new Regex(@"^(\d+)번째 구간\(([^)]+)\)부터");
        static readonly Regex Hop = new Regex(@"^(\d+)\) (\S+) (\d+)ms$");
        static readonly string[] Days = { "일", "월", "화", "수", "목", "금", "토" };

        // 통신사 구간이나 그 너머에서 시작된 튐. 공유기 없는 연결에서는 첫 구간이 이미 통신사 회선이다.
        static bool Outside(ReportData d, SpikeEvent e)
        {
            return !SpikeKinds.FromPc(e.Kind) && (d.NoRouter || e.Cat != Category.Local);
        }

        // 지연이 이어진 시간의 합. 손실 구간의 길이는 드문드문 빠진 동안이라 지연 시간으로 세지 않는다.
        static double Seconds(IEnumerable<SpikeEvent> events)
        {
            return events.Where(e => !e.IsLoss).Sum(e => (double)e.Seconds);
        }

        // 처음 나오는 공인 주소의 구간 번호. 그 앞의 사설 주소는 이용자의 장비(공유기 두 대 등)일 수 있다.
        static int FirstPublic(ReportData d)
        {
            IPAddress ip;
            foreach (RouteHop h in d.UsualRoute)
                if (h.Address != null && !Checks.IsPrivate(h.Address)) return h.Ttl;
            foreach (SpikeEvent e in d.Events)
            {
                foreach (string part in Fact(e, "튄 순간 경로").Split(new[] { " · " }, StringSplitOptions.None))
                {
                    Match m = Hop.Match(part);
                    if (m.Success && IPAddress.TryParse(m.Groups[2].Value, out ip) && !Checks.IsPrivate(ip)) return int.Parse(m.Groups[1].Value, Inv);
                }
            }
            return int.MaxValue;
        }

        // 보고서에 적을 장비 이름. 이용자의 장비일 수 있는 앞쪽 구간의 사설 주소는 적지 않는다.
        static string Shown(ReportData d, int ttl, string address)
        {
            IPAddress ip;
            if (ttl >= d.PublicFrom || !IPAddress.TryParse(address, out ip) || !Checks.IsPrivate(ip)) return address;
            return ttl == 1 && !d.NoRouter ? "이용자 공유기" : "사설 주소 장비";
        }

        // 파일을 만들고 경로를 돌려준다. 실패하면 예외.
        public static string Save(ReportData d, string dir)
        {
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "PingWatch 회선 보고서 " + d.To.ToString("yyyy-MM-dd HHmm", Inv) + ".html");
            File.WriteAllText(path, Html(d), new UTF8Encoding(true));
            return path;
        }

        public static string Html(ReportData d)
        {
            var b = new StringBuilder();
            d.PublicFrom = FirstPublic(d);
            List<SpikeEvent> outside = d.Events.Where(e => Outside(d, e)).ToList(), delays = outside.Where(e => !e.IsLoss).ToList();
            // 공유기가 잠깐 답하지 않은 때의 기록 한두 건으로 전체의 결론이 바뀌지 않게, 결론은 전체 기록에서의 비율로 정한다.
            List<SpikeEvent> near = outside.Where(e => e.Cat == Category.Line || e.Cat == Category.Remote).ToList();
            int muted = near.Count(e => Fact(e, "판단").Contains(Explainer.MutedMark));
            d.GatewayMuted = muted * 2 > outside.Count;
            d.NearMuted = muted * 2 > near.Count;
            int own = d.Events.Count(e => SpikeKinds.FromPc(e.Kind)), local = d.Events.Count - outside.Count - own;
            double watched = d.Slots.Sum(s => (double)s.Seconds);
            int sent = d.Slots.Sum(s => s.Sent), lost = d.Slots.Sum(s => s.Lost);

            b.Append("<!DOCTYPE html>\n<html lang=\"ko\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\">\n");
            b.Append("<title>인터넷 회선 품질 측정 보고서</title>\n<style>").Append(Css).Append("</style></head><body><main>\n");
            b.Append("<header><h1>인터넷 회선 품질 측정 보고서</h1><p>측정 기간 ").Append(Day(d.From)).Append(" ~ ").Append(Day(d.To))
             .Append(" · 작성 ").Append(d.To.ToString("yyyy-MM-dd HH:mm", Inv)).Append(" · PingWatch ").Append(E(AppVersion.Text)).Append(" 자동 측정</p></header>\n");

            b.Append("<h2>1. 요약</h2>\n<div class=\"cards\">");
            Card(b, "감시 시간", Fmt.Span(watched));
            Card(b, "회선 지연", delays.Count + "회");
            Card(b, "지연 시간 합계", Fmt.Span(Seconds(delays)));
            double peak = delays.Where(e => !double.IsNaN(e.PeakExt)).Select(e => e.PeakExt).DefaultIfEmpty(double.NaN).Max();
            Card(b, "최대 응답 시간", Fmt.Ms(peak));
            Card(b, "외부 핑 손실률", (sent > 0 ? 100.0 * lost / sent : 0).ToString("0.00", Inv) + "%");
            b.Append("</div>\n");
            Conclusion(b, d, outside, delays);

            b.Append("<h2>2. 지연 시작 구간</h2>\n");
            Segments(b, d, outside);
            Route(b, d, delays);

            b.Append("<h2>3. 시간대별 분포</h2>\n");
            Hours(b, d, delays, watched);
            Daily(b, d, delays);

            b.Append("<h2>4. 지연 기록</h2>\n");
            Events(b, d, outside, own, local);

            b.Append("<h2>5. 측정 환경과 방법</h2>\n");
            Method(b, d);
            b.Append("<footer>통신사 장비의 IP 주소가 포함되어 있으므로 공개 게시판에는 게시하지 않는다. 이용자 PC의 이름, 사설 IP, MAC 주소, 실행 프로그램 정보는 포함하지 않았다.</footer>\n");
            b.Append("</main></body></html>\n");
            return b.ToString();
        }

        static void Conclusion(StringBuilder b, ReportData d, List<SpikeEvent> outside, List<SpikeEvent> delays)
        {
            b.Append("<p>");
            if (d.Events.Count == 0)
            {
                b.Append("측정 기간 동안 기록된 지연과 손실이 없다.</p>\n");
                return;
            }
            double all = Seconds(d.Events);
            int leaks = d.Events.Count(e => e.IsLoss), lags = d.Events.Count - leaks, farLeaks = outside.Count - delays.Count;
            int share = all > 0 ? (int)Math.Round(100 * Seconds(delays) / all) : 0;
            b.Append("측정 기간에 ");
            if (lags > 0) b.Append("지연이 ").Append(lags).Append("회(총 ").Append(Fmt.Span(all)).Append(")").Append(leaks > 0 ? ", " : "");
            if (leaks > 0) b.Append("간헐적 패킷 손실 구간이 ").Append(leaks).Append("회");
            b.Append(" 발생하였다.");

            // 지연은 이어진 시간으로, 손실은 횟수로만 셀 수 있어서 따로 말한다. 손실 구간은 랜카드 오류나 사용량과 견주지 않았으므로 어디서 빠졌는지만 적는다.
            bool farDelay = lags > 0 && share >= 50, farLoss = leaks > 0 && farLeaks * 2 >= leaks;
            if (farDelay)
                b.Append(" 지연 시간의 <strong>").Append(share)
                 .Append(d.NoRouter ? "%가 통신사 첫 장비까지의 구간 또는 그 이후에서 시작되었으며, 이 PC의 사용량이나 랜카드 오류로 설명되지 않는다.</strong>"
                    : d.GatewayMuted ? "%가 이 PC의 사용량이나 랜카드 오류로 설명되지 않는다.</strong>"
                    : "%가 공유기까지의 응답이 정상인 상태에서 그 이후 구간에서 시작되었다.</strong>");
            else if (lags > 0)
                b.Append(" 지연 시간의 ").Append(100 - share).Append("%는 ").Append(d.NoRouter ? "" : "PC와 공유기 사이에서 시작되었거나 ").Append("이 PC의 사용량, 랜카드·케이블로 설명된다.");
            if (leaks > 0 && !d.NoRouter && !d.GatewayMuted)
                b.Append(" 손실 구간은 ").Append(farLeaks == 0 ? "모두 PC와 공유기 사이에서" : farLeaks == leaks ? "모두 공유기 이후 구간에서" : leaks + "회 가운데 " + farLeaks + "회가 공유기 이후 구간에서").Append(" 발생하였다.");
            if (d.GatewayMuted && !d.NoRouter) b.Append(" 공유기가 측정에 응답하지 않아 공유기 구간과 통신사 구간은 구분하지 못하였다.");

            bool far = farDelay || farLoss, near = (lags > 0 && !farDelay) || (leaks > 0 && !farLoss);
            if (far && near) b.Append(d.NoRouter ? " PC의 사용량과 랜 케이블, 통신사 구간을 함께 점검할 필요가 있다." : " PC와 공유기 구간, 통신사 구간을 함께 점검할 필요가 있다.");
            else if (near) b.Append(" 통신사 점검에 앞서 랜 케이블").Append(d.NoRouter ? "" : ", 공유기").Append(", PC의 사용량을 먼저 확인할 필요가 있다.");
            else if (outside.Any(e => e.Cat == Category.Local)) b.Append(" 랜 케이블과 모뎀, 가입자 회선을 포함한 점검이 필요하다.");   // 공유기 없는 연결에서만
            else if (d.NoRouter || !d.GatewayMuted) b.Append(" 통신사 구간의 점검이 필요하다.");
            if (far && outside.Any(e => e.Cat != Category.Beyond)) b.Append(" 같은 회선을 사용하는 다른 기기의 사용량은 측정 범위에 포함되지 않는다.");
            int from, count;
            if (PeakHours(d, delays, out from, out count))
                b.Append(" 통신사 구간의 지연은 ").Append(from).Append("~").Append((from + 3) % 24).Append("시에 ")
                 .Append((int)Math.Round(100.0 * count / delays.Count)).Append("%가 집중되었다.");
            if (d.Events.Count < 5 || d.Slots.Sum(s => (double)s.Seconds) < 3600) b.Append(" 다만 측정량이 적으므로 추가 측정이 필요하다.");
            b.Append("</p>\n");
        }

        // 세 시간 안에 절반 넘게 몰렸는지. 그 시간대를 더 오래 감시해서 많아 보이는 것이면 몰렸다고 하지 않는다.
        static bool PeakHours(ReportData d, List<SpikeEvent> events, out int from, out int count)
        {
            from = count = 0;
            if (events.Count < 10) return false;
            var hits = new int[24];
            var watched = new double[24];
            foreach (SpikeEvent e in events) hits[e.Start.Hour]++;
            foreach (HistorySlot s in d.Slots) watched[s.Start.Hour] += s.Seconds;
            for (int h = 0; h < 24; h++)
            {
                int n = hits[h] + hits[(h + 1) % 24] + hits[(h + 2) % 24];
                if (n <= count) continue;
                count = n;
                from = h;
            }
            double inside = watched[from] + watched[(from + 1) % 24] + watched[(from + 2) % 24];
            return count * 2 >= events.Count && count * watched.Sum() >= 1.5 * inside * events.Count;
        }

        static string Meaning(ReportData d, Category c)
        {
            switch (c)
            {
                case Category.Local:   // 공유기 없는 연결에서만 나온다
                    return "통신사 첫 장비부터 응답 지연. 모뎀과 가입자 회선을 포함한 구간";
                case Category.Line:
                    return d.NoRouter ? "통신사 첫 장비는 정상이고 그다음 장비부터 응답 지연. 통신사 망 구간"
                        : d.NearMuted ? "통신사 첫 장비부터 응답 지연. 공유기가 응답하지 않아 공유기 구간과 구분하지 못함"
                        : "공유기는 정상이고 통신사 첫 장비부터 응답 지연. 가입자 회선 구간";
                case Category.Beyond:
                    return "통신사 첫 장비까지 정상이고 그 이후부터 응답 지연. 통신사 망 내부 또는 연동 구간";
                default:
                    return d.NearMuted ? "외부 서버의 응답 지연. 공유기와 통신사 장비가 응답하지 않아 세부 구간 미측정"
                        : (d.NoRouter ? "첫 구간은" : "공유기는") + " 정상이고 외부만 응답 지연. 통신사 장비가 응답하지 않아 세부 구간 미측정";
            }
        }

        static void Segments(StringBuilder b, ReportData d, List<SpikeEvent> outside)
        {
            if (outside.Count == 0)
            {
                b.Append("<p>통신사 구간에서 시작된 지연은 기록되지 않았다.</p>\n");
                return;
            }
            double total = Seconds(outside);
            b.Append("<table><thead><tr><th>구간</th><th class=\"n\">지연</th><th class=\"n\">합계</th><th class=\"n\">비율</th><th class=\"n\">손실 구간</th><th>판정 근거</th></tr></thead><tbody>\n");
            foreach (Category c in Categories.All)
            {
                List<SpikeEvent> list = outside.Where(e => e.Cat == c).ToList();
                if (list.Count == 0) continue;
                double sec = Seconds(list);
                int leaks = list.Count(e => e.IsLoss);
                b.Append("<tr><td>").Append(E(Categories.Name(c, d.NoRouter))).Append("</td><td class=\"n\">").Append(list.Count - leaks).Append("회</td><td class=\"n\">")
                 .Append(Fmt.Span(sec)).Append("</td><td class=\"n\">").Append(Math.Round(100 * sec / Math.Max(1, total)).ToString("0", Inv)).Append("%</td><td class=\"n\">")
                 .Append(leaks).Append("회</td><td>").Append(Meaning(d, c)).Append("</td></tr>\n");
            }
            b.Append("</tbody></table>\n");
        }

        // 지연이 발생한 순간에 잰 경로. 몇 번째 장비부터 느려졌는지가 통신사 점검의 출발점이 된다.
        static void Route(StringBuilder b, ReportData d, List<SpikeEvent> delays)
        {
            var starts = new List<string>();
            SpikeEvent shown = null;
            foreach (SpikeEvent e in delays)
            {
                Match m = StartPoint.Match(Fact(e, "지연 시작 지점"));
                if (!m.Success) continue;
                starts.Add(m.Groups[1].Value + "번째 구간 " + Shown(d, int.Parse(m.Groups[1].Value, Inv), m.Groups[2].Value));
                if (Fact(e, "튄 순간 경로").Length > 0 && (shown == null || e.PeakExcess > shown.PeakExcess)) shown = e;
            }
            if (starts.Count > 0)
            {
                var top = starts.GroupBy(s => s).OrderByDescending(g => g.Count()).ToList();
                b.Append("<p>지연이 발생한 순간에 잰 경로에서 시작 지점을 ").Append(starts.Count).Append("회 확인하였다. ");
                if (top.Count == 1) b.Append(starts.Count > 1 ? "모두 " : "").Append("<strong>").Append(E(top[0].Key)).Append("</strong>에서 시작되었다.");
                else
                    b.Append("<strong>").Append(E(top[0].Key)).Append("</strong>에서 시작된 경우가 ").Append(top[0].Count()).Append("회로 가장 많다. 그 밖의 시작 지점: ")
                     .Append(E(string.Join(", ", top.Skip(1).Take(4).Select(g => g.Key + " " + g.Count() + "회")))).Append(".");
                b.Append("</p>\n");
            }
            RouteHop[] usual = d.UsualRoute;
            var slow = new Dictionary<int, double>();
            var seen = new Dictionary<int, string>();
            if (shown != null)
            {
                foreach (string part in Fact(shown, "튄 순간 경로").Split(new[] { " · " }, StringSplitOptions.None))
                {
                    Match m = Hop.Match(part);
                    if (!m.Success) continue;
                    int ttl = int.Parse(m.Groups[1].Value, Inv);
                    slow[ttl] = double.Parse(m.Groups[3].Value, Inv);
                    seen[ttl] = m.Groups[2].Value;
                }
            }
            int last = Math.Max(usual.Length, slow.Count > 0 ? slow.Keys.Max() : 0);
            if (last == 0) return;
            b.Append("<table class=\"route\"><caption>외부 기준 서버까지의 경로").Append(shown != null ? " (지연 시 측정: " + shown.Start.ToString("yyyy-MM-dd HH:mm:ss", Inv) + ")" : "")
             .Append("</caption><thead><tr><th class=\"n\">구간</th><th>장비 주소</th><th class=\"n\">평소</th>");
            if (shown != null) b.Append("<th class=\"n\">지연 시</th><th class=\"n\">증가</th>");
            b.Append("</tr></thead><tbody>\n");
            for (int ttl = 1; ttl <= last; ttl++)
            {
                RouteHop u = ttl <= usual.Length ? usual[ttl - 1] : null;
                double before = u == null ? double.NaN : u.Rtt, now;
                bool has = slow.TryGetValue(ttl, out now);
                string at = has ? seen[ttl] : u != null && u.Address != null ? u.Address.ToString() : null;
                if (at != null) at = Shown(d, ttl, at);
                double rise = has && !double.IsNaN(before) ? now - before : double.NaN;
                b.Append(rise >= d.SpikeMs / 2.0 ? "<tr class=\"hot\">" : "<tr>").Append("<td class=\"n\">").Append(ttl).Append("</td><td>")
                 .Append(E(at ?? "응답 없음")).Append("</td><td class=\"n\">").Append(Fmt.Ms(before)).Append("</td>");
                if (shown != null)
                    b.Append("<td class=\"n\">").Append(has ? Fmt.Ms(now) : "-").Append("</td><td class=\"n\">")
                     .Append(double.IsNaN(rise) ? "-" : rise.ToString("+0;-0;0", Inv)).Append("</td>");
                b.Append("</tr>\n");
            }
            b.Append("</tbody></table>\n");
        }

        static string Fact(SpikeEvent e, string name)
        {
            foreach (string[] f in e.Facts) if (f[0] == name) return f[1];
            return "";
        }

        static void Hours(StringBuilder b, ReportData d, List<SpikeEvent> delays, double watchedAll)
        {
            var watched = new double[24];
            var slow = new double[24];
            foreach (HistorySlot s in d.Slots) watched[s.Start.Hour] += s.Seconds;
            foreach (SpikeEvent e in delays)
            {
                // 정시를 넘긴 지연은 걸친 시간대에 나누어 더한다.
                int at = (int)e.Start.TimeOfDay.TotalSeconds, rest = e.Seconds;
                while (rest > 0)
                {
                    int part = Math.Min(rest, 3600 - at % 3600);
                    slow[at / 3600 % 24] += part;
                    at += part;
                    rest -= part;
                }
            }
            if (watchedAll <= 0) return;
            // 시간대마다 감시한 양이 다르므로 '감시 1시간당 지연 시간(초)'으로 비교한다. 10분도 안 본 시간대는 비워 둔다.
            var rate = new double[24];
            for (int h = 0; h < 24; h++) rate[h] = watched[h] >= 600 ? slow[h] / (watched[h] / 3600) : double.NaN;
            double max = Math.Max(10, rate.Where(r => !double.IsNaN(r)).DefaultIfEmpty(0).Max());
            const int w = 720, h0 = 150, left = 36;
            double cw = (w - left) / 24.0;
            b.Append("<figure><svg viewBox=\"0 0 ").Append(w).Append(" 190\" role=\"img\" aria-label=\"시간대별 지연 시간\">\n");
            for (int k = 0; k <= 2; k++)
            {
                double y = 10 + h0 * (1 - k / 2.0);
                b.Append("<line x1=\"").Append(left).Append("\" x2=\"").Append(w).Append("\" y1=\"").Append(N(y)).Append("\" y2=\"").Append(N(y)).Append("\" class=\"grid\"/>")
                 .Append("<text x=\"").Append(left - 6).Append("\" y=\"").Append(N(y + 4)).Append("\" class=\"axis end\">").Append((max * k / 2).ToString("0", Inv)).Append("</text>\n");
            }
            for (int h = 0; h < 24; h++)
            {
                double x = left + h * cw;
                if (double.IsNaN(rate[h]))
                    b.Append("<rect x=\"").Append(N(x + 2)).Append("\" y=\"10\" width=\"").Append(N(cw - 4)).Append("\" height=\"").Append(h0).Append("\" class=\"none\"/>");
                else
                {
                    double bar = Math.Max(rate[h] > 0 ? 2 : 0, rate[h] / max * h0);
                    b.Append("<rect x=\"").Append(N(x + 3)).Append("\" y=\"").Append(N(10 + h0 - bar)).Append("\" width=\"").Append(N(cw - 6)).Append("\" height=\"").Append(N(bar)).Append("\" class=\"bar\"/>");
                }
                if (h % 3 == 0) b.Append("<text x=\"").Append(N(x + cw / 2)).Append("\" y=\"178\" class=\"axis mid\">").Append(h).Append("시</text>");
                b.Append('\n');
            }
            b.Append("</svg><figcaption>감시 1시간당 통신사 구간의 지연 시간(초). 회색은 감시 시간이 10분 미만인 시간대</figcaption></figure>\n");
        }

        static void Daily(StringBuilder b, ReportData d, List<SpikeEvent> delays)
        {
            var days = d.Slots.GroupBy(s => s.Start.Date).OrderBy(g => g.Key).ToList();
            if (days.Count == 0) return;
            b.Append("<table><thead><tr><th>날짜</th><th class=\"n\">감시 시간</th><th class=\"n\">평소 응답</th><th class=\"n\">95%</th><th class=\"n\">손실률</th><th class=\"n\">회선 지연</th><th class=\"n\">합계</th></tr></thead><tbody>\n");
            foreach (var g in days)
            {
                double sec = g.Sum(s => (double)s.Seconds);
                int sent = g.Sum(s => s.Sent), lost = g.Sum(s => s.Lost);
                List<SpikeEvent> list = delays.Where(e => e.Start.Date == g.Key).ToList();
                b.Append("<tr><td>").Append(Day(g.Key)).Append("</td><td class=\"n\">").Append(Fmt.Span(sec)).Append("</td><td class=\"n\">").Append(Fmt.Ms(Mean(g, s => s.Ping)))
                 .Append("</td><td class=\"n\">").Append(Fmt.Ms(Mean(g, s => s.P95))).Append("</td><td class=\"n\">").Append((sent > 0 ? 100.0 * lost / sent : 0).ToString("0.00", Inv))
                 .Append("%</td><td class=\"n\">").Append(list.Count).Append("회</td><td class=\"n\">").Append(Fmt.Span(Seconds(list))).Append("</td></tr>\n");
            }
            b.Append("</tbody></table>\n");
        }

        // 감시한 시간으로 무게를 준 평균.
        public static double Mean(IEnumerable<HistorySlot> slots, Func<HistorySlot, double> pick)
        {
            double sum = 0, weight = 0;
            foreach (HistorySlot s in slots)
            {
                double v = pick(s);
                if (double.IsNaN(v)) continue;
                sum += v * s.Seconds;
                weight += s.Seconds;
            }
            return weight > 0 ? sum / weight : double.NaN;
        }

        static void Events(StringBuilder b, ReportData d, List<SpikeEvent> outside, int own, int local)
        {
            if (outside.Count > 0)
            {
                // 많으면 길고 심한 것부터 고르고, 보여 줄 때는 다시 시간순으로.
                List<SpikeEvent> rows = outside;
                if (outside.Count > MaxRows)
                {
                    List<SpikeEvent> worst = outside.Where(e => e.IsLoss).OrderByDescending(e => e.LossPct).Take(MaxLossRows).ToList();
                    worst.AddRange(outside.Where(e => !e.IsLoss).OrderByDescending(e => e.Seconds).ThenByDescending(e => e.PeakExt).Take(MaxRows - worst.Count));
                    rows = worst.OrderBy(e => e.Start).ToList();
                    b.Append("<p>").Append(outside.Count).Append("회 가운데 지속 시간이 길거나 손실률이 높은 ").Append(rows.Count).Append("회를 표시하였다.</p>\n");
                }
                b.Append("<table class=\"events\"><thead><tr><th>발생 시각</th><th class=\"n\">지속</th><th>시작 구간</th><th class=\"n\">최대 응답 (증가)</th><th>비고</th></tr></thead><tbody>\n");
                foreach (SpikeEvent e in rows)
                {
                    string peak = e.IsLoss ? "손실 " + e.LossPct.ToString("0.0", Inv) + "%"
                        : double.IsNaN(e.PeakExt) ? "응답 없음"
                        : Fmt.Ms(e.PeakExt) + (double.IsNaN(e.PeakExcess) ? "" : " (" + e.PeakExcess.ToString("+0;-0;0", Inv) + ")");
                    Match m = StartPoint.Match(Fact(e, "지연 시작 지점"));
                    b.Append("<tr><td>").Append(e.Start.ToString("yyyy-MM-dd HH:mm:ss", Inv)).Append("</td><td class=\"n\">").Append(Fmt.Span(e.Seconds)).Append("</td><td>")
                     .Append(E(Categories.Short(e.Cat, d.NoRouter))).Append("</td><td class=\"n\">").Append(peak).Append("</td><td>")
                     .Append(m.Success ? E(m.Groups[1].Value + "번째 구간(" + Shown(d, int.Parse(m.Groups[1].Value, Inv), m.Groups[2].Value) + ")부터")
                        : e.IsLoss ? "간헐적 패킷 손실" : "").Append("</td></tr>\n");
                }
                b.Append("</tbody></table>\n");
            }
            if (own + local > 0)
            {
                var parts = new List<string>();
                if (local > 0) parts.Add("PC와 공유기 사이에서 시작된 " + local + "회");
                if (own > 0) parts.Add("이 PC의 사용량이나 랜카드·케이블로 설명되는 " + own + "회");
                b.Append("<p>").Append(string.Join(", ", parts)).Append("는 통신사 구간과 무관하여 표에서 제외하였다.</p>\n");
            }
        }

        static void Method(StringBuilder b, ReportData d)
        {
            b.Append("<table class=\"kv\"><tbody>\n");
            if (d.Connected)
            {
                Row(b, "연결 방식", (d.Wireless ? "무선(와이파이)" : "유선" + (d.LinkMbps > 0 ? ", 링크 속도 " + d.LinkMbps + " Mbps" : "")) + (d.NoRouter ? ", 공유기 없이 직접 연결" : ""));
                if (!string.IsNullOrEmpty(d.Adapter)) Row(b, "랜카드", d.Adapter);
            }
            Row(b, "측정 대상", (d.NoRouter ? "" : "이용자 공유기" + (d.GatewayMuted ? "(응답 없음)" : "") + ", ") +
                "통신사 첫 장비" + (!string.IsNullOrEmpty(d.IspHop) ? "(" + d.IspHop + ")" : d.Connected ? "(응답 없음)" : "") + ", 외부 기준 서버(" + string.Join(", ", d.Targets) + ")");
            Row(b, "측정 간격", (d.IntervalMs / 1000.0).ToString("0.##", Inv) + "초마다 모든 대상에 동시에 ICMP echo 전송");
            Row(b, "지연 판정", "외부 기준 서버 전체의 응답 시간이 평소값(최근 10분의 하위 25%)보다 " + d.SpikeMs + "ms 이상 증가하거나 응답이 없는 구간");
            Row(b, "시작 구간 판정", "외부 증가분의 절반 이상이 이미 나타나는 가장 앞 구간");
            Row(b, "손실 판정", "서로 다른 외부 서버의 응답 누락이 2분 안에 4회 이상 발생한 구간");
            if (d.Line != null && d.Line.Error == null)
                Row(b, "회선 부하 검사", d.Line.At.ToString("yyyy-MM-dd HH:mm", Inv) + (d.Line.Wireless ? " · 무선 연결에서 측정" : "") + " · 다운로드 " + LineTestResult.Speed(d.Line.DownMbps) + " · 업로드 " + LineTestResult.Speed(d.Line.UpMbps) +
                    " · 외부 응답 시간 대기 시 " + Fmt.Ms(d.Line.Idle) + ", 다운로드 중 " + Fmt.Ms(d.Line.Down) + ", 업로드 중 " + Fmt.Ms(d.Line.Up));
            b.Append("</tbody></table>\n");
        }

        static void Row(StringBuilder b, string name, string value)
        {
            b.Append("<tr><th>").Append(name).Append("</th><td>").Append(E(value)).Append("</td></tr>\n");
        }

        static void Card(StringBuilder b, string label, string value)
        {
            b.Append("<div><span>").Append(label).Append("</span><b>").Append(E(value)).Append("</b></div>");
        }

        static string Day(DateTime t)
        {
            return t.ToString("yyyy-MM-dd", Inv) + "(" + Days[(int)t.DayOfWeek] + ")";
        }

        static string N(double v)
        {
            return v.ToString("0.#", Inv);
        }

        static string E(string s)
        {
            return WebUtility.HtmlEncode(s);
        }

        const string Css = @"
:root{color-scheme:light}
*{box-sizing:border-box}
body{margin:0;background:#f3f4f6;color:#1f2937;font:14px/1.65 'Malgun Gothic','Apple SD Gothic Neo',sans-serif}
main{max-width:860px;margin:32px auto;padding:44px 52px;background:#fff;border:1px solid #e5e7eb}
header{border-bottom:2px solid #1f2937;margin-bottom:28px;padding-bottom:12px}
h1{font-size:24px;margin:0 0 6px}
header p{margin:0;color:#6b7280;font-size:13px}
h2{font-size:17px;margin:34px 0 12px}
p{margin:10px 0}
strong{color:#b91c1c}
.cards{display:grid;grid-template-columns:repeat(5,1fr);gap:10px;margin-bottom:14px}
.cards div{border:1px solid #e5e7eb;padding:10px 12px}
.cards span{display:block;font-size:12px;color:#6b7280}
.cards b{font-size:17px}
table{width:100%;border-collapse:collapse;margin:12px 0;font-size:13px}
caption{text-align:left;font-weight:bold;padding-bottom:6px}
th,td{padding:6px 8px;border-bottom:1px solid #e5e7eb;text-align:left;vertical-align:top}
thead th{border-bottom:1.5px solid #9ca3af;color:#4b5563;font-weight:600;white-space:nowrap}
.n{text-align:right;white-space:nowrap;font-variant-numeric:tabular-nums}
.events td:first-child{white-space:nowrap}
.route th.n{width:96px}.route th:first-child{width:52px}
.hot td{background:#fef2f2;color:#b91c1c}
.kv th{width:130px;color:#4b5563;font-weight:600}
figure{margin:12px 0}
svg{width:100%;height:auto}
.bar{fill:#dc2626}.none{fill:#f3f4f6}.grid{stroke:#e5e7eb}
.axis{font-size:11px;fill:#6b7280}.end{text-anchor:end}.mid{text-anchor:middle}
figcaption{font-size:12px;color:#6b7280}
footer{margin-top:36px;padding-top:12px;border-top:1px solid #e5e7eb;font-size:12px;color:#6b7280}
@media print{body{background:#fff}main{margin:0;padding:0;border:0;max-width:none}tr,figure{break-inside:avoid}h2{break-after:avoid}.hot td,.bar,.none{-webkit-print-color-adjust:exact;print-color-adjust:exact}}
@media (max-width:640px){main{margin:0;padding:20px}.cards{grid-template-columns:repeat(2,1fr)}}
";
    }
}
