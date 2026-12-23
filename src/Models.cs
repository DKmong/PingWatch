using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;

namespace PingWatch
{
    enum Level { Warn, Ok, Info }

    sealed class Finding
    {
        public readonly Level Level;
        public readonly string Text;
        public readonly string Fix;

        public Finding(Level level, string text, string fix)
        {
            Level = level;
            Text = text;
            Fix = fix ?? "";
        }
    }

    enum Category { Local, Line, Beyond, Remote }

    static class Categories
    {
        public static readonly Category[] All = { Category.Local, Category.Line, Category.Beyond, Category.Remote };

        // 공유기 없이 PC가 통신사에 바로 붙은 연결(PPPoE, LTE 모뎀)인지. 감시 스레드가 쓰고 화면이 읽는다.
        public static volatile bool NoRouter;

        // Short가 돌려준 이름에서 구간을 되찾는다 (지난 기록 읽기).
        public static bool FromShort(string name, out Category c, out bool noRouter)
        {
            noRouter = name == "PC~첫 구간" || name == "통신사 망" || name == "첫 구간 너머";
            switch (name)
            {
                case "PC~공유기": case "PC~첫 구간": c = Category.Local; return true;
                case "집 회선": case "통신사 망": c = Category.Line; return true;
                case "통신사 너머": c = Category.Beyond; return true;
                case "공유기 너머": case "첫 구간 너머": c = Category.Remote; return true;
                default: c = Category.Remote; return false;
            }
        }

        public static string Name(Category c) { return Name(c, NoRouter); }
        public static string Short(Category c) { return Short(c, NoRouter); }

        public static string Name(Category c, bool noRouter)
        {
            if (noRouter)
            {
                switch (c)
                {
                    case Category.Local: return "PC~통신사 첫 장비 구간(모뎀·집 회선)";
                    case Category.Line: return "통신사 망 구간";
                    case Category.Beyond: return "통신사 너머(백본/서버 경로)";
                    default: return "첫 구간 너머(통신사 구간 미확인)";
                }
            }
            switch (c)
            {
                case Category.Local: return "PC~공유기 구간";
                case Category.Line: return "공유기~통신사 구간(집 회선)";
                case Category.Beyond: return "통신사 너머(백본/서버 경로)";
                default: return "공유기 너머(통신사 구간 미확인)";
            }
        }

        public static string Short(Category c, bool noRouter)
        {
            if (noRouter)
            {
                switch (c)
                {
                    case Category.Local: return "PC~첫 구간";
                    case Category.Line: return "통신사 망";
                    case Category.Beyond: return "통신사 너머";
                    default: return "첫 구간 너머";
                }
            }
            switch (c)
            {
                case Category.Local: return "PC~공유기";
                case Category.Line: return "집 회선";
                case Category.Beyond: return "통신사 너머";
                default: return "공유기 너머";
            }
        }

        const string AskIsp = "'지난 기록'에서 보고서를 만들어 통신사에 보내세요.";

        public static string Advice(Category c, bool wireless)
        {
            if (NoRouter)
            {
                switch (c)
                {
                    case Category.Local:
                        return wireless
                            ? "와이파이 구간 문제예요. 유선 연결이 가장 확실해요."
                            : "랜카드 절전 끄기, 랜 케이블 교체, 모뎀 재부팅. 그래도 반복되면 통신사 회선 문제예요. " + AskIsp;
                    case Category.Line:
                    case Category.Beyond:
                        return "집에서 고칠 수 있는 구간이 아니에요. 반복되면 " + AskIsp;
                    default:
                        return "집에서 확인할 수 있는 것은 모뎀과 케이블뿐이에요. 반복되면 " + AskIsp;
                }
            }
            switch (c)
            {
                case Category.Local:
                    return wireless
                        ? "와이파이 구간 문제예요. 유선 연결이 가장 확실하고, 안 되면 5GHz로 공유기 가까이에서 쓰세요."
                        : "랜카드 절전 끄기, 랜 케이블과 공유기 포트 교체, 공유기 재부팅. 재부팅 후에도 반복되면 공유기 노후/과열을 의심하세요.";
                case Category.Line:
                    return "같은 회선의 다른 기기(PC, 폰, TV, 콘솔) 업/다운로드를 확인하세요. 아무도 안 쓰는데 튀면 통신사 회선 문제예요. " + AskIsp;
                case Category.Beyond:
                    return "집에서 고칠 수 있는 구간이 아니에요. 반복되면 " + AskIsp;
                default:
                    return "같은 회선의 다른 기기 사용 여부를 확인하세요. 아무도 안 쓰는데 튀면 통신사 쪽 문제일 수 있어요.";
            }
        }

        // 어떤 근거로 이 구간을 골랐는지 사람 말로.
        public static string Why(Category c)
        {
            if (NoRouter)
            {
                switch (c)
                {
                    case Category.Local:
                        return "통신사 첫 장비까지의 핑부터 같이 늘었어요. 내 PC와 통신사 첫 장비 사이(랜카드, 케이블, 모뎀, 집 회선)에서 생긴 지연이에요.";
                    case Category.Line:
                        return "통신사 첫 장비는 멀쩡하고 그다음 통신사 구간부터 늘었어요. 통신사 망 안에서 생긴 지연이에요.";
                    case Category.Beyond:
                        return "통신사 구간은 멀쩡하고 외부 서버만 늘었어요. 통신사 너머 인터넷 경로에서 생긴 지연이에요.";
                    default:
                        return "첫 구간은 멀쩡하고 외부 서버만 늘었어요. 통신사 구간을 더 재지 못해서 어디서 생겼는지는 구분하지 못해요.";
                }
            }
            switch (c)
            {
                case Category.Local:
                    return "공유기까지의 핑부터 같이 늘었어요. 내 PC와 공유기 사이(랜카드, 케이블, 공유기)에서 생긴 지연이에요.";
                case Category.Line:
                    return "공유기는 멀쩡하고 통신사 첫 구간부터 늘었어요. 공유기와 통신사 사이(집 인터넷 회선)에서 생긴 지연이에요.";
                case Category.Beyond:
                    return "공유기와 통신사 첫 구간은 멀쩡하고 외부 서버만 늘었어요. 통신사 너머 인터넷 경로에서 생긴 지연이에요.";
                default:
                    return "공유기는 멀쩡하고 외부 서버만 늘었어요. 통신사 구간을 못 재서 집 회선인지 그 너머인지는 구분하지 못해요.";
            }
        }
    }

    // 튐 이유 분류 (튐 기록의 Kind). 튐 해결 가이드가 이 이름으로 묶는다.
    static class SpikeKinds
    {
        public const string Link = "연결 끊김";
        public const string Loss = "패킷 손실";
        public const string NicError = "랜카드 오류";
        public const string Cpu = "CPU 과부하";
        public const string Upload = "이 PC 업로드";
        public const string Download = "이 PC 다운로드";
        public const string Update = "윈도우 업데이트";
        public const string Wifi = "와이파이 구간";
        public const string Local = "PC~공유기 구간";
        public const string Home = "다른 기기·통신사";
        public const string Beyond = "통신사 너머";

        // 화면에 보일 이름. 상수는 묶는 키라 그대로 두고, 공유기 없는 연결에서만 보이는 말을 바꾼다.
        public static string Show(string kind)
        {
            if (Categories.NoRouter)
            {
                if (kind == Local) return "PC~첫 구간";
                if (kind == Home) return "통신사 쪽";
            }
            return kind;
        }

        // 이 PC의 사용량이나 랜카드·케이블로 설명되는 튐. 어느 구간에서 보였든 다른 기기나 통신사 탓이 아니다.
        public static bool FromPc(string kind)
        {
            return kind == Upload || kind == Download || kind == Update || kind == Cpu || kind == NicError || kind == Link;
        }

        // 분류가 따로 적혀 있지 않은 예전 기록에서, 한 줄 이유로 분류를 되찾는다.
        public static string Guess(SpikeEvent e)
        {
            if (e.IsLoss) return Loss;
            string[] heads = { "랜카드 오류", "CPU ", "이 PC 업로드", "이 PC 다운로드", "윈도우 업데이트", "와이파이 구간", "이 PC는 조용함" };
            string[] kinds = { NicError, Cpu, Upload, Download, Update, Wifi, Home };
            for (int i = 0; i < heads.Length; i++)
            {
                if (e.Headline.StartsWith(heads[i], StringComparison.Ordinal)) return kinds[i];   // 이 분류들은 예전 기록에서도 이 말로 시작한다
            }
            return e.Cat == Category.Local ? Local : e.Cat == Category.Beyond ? Beyond : Home;
        }
    }

    // 가장 잦은 이유가 이 PC나 랜선에 있을 때 그 이유. 화면에서 구간보다 앞세운다: 이 PC의 업로드로 튀었는데
    // 구간만 보고 '집 회선: 다른 기기를 확인하세요'라고 하면 엉뚱한 곳을 보게 된다.
    sealed class OwnCause
    {
        public string Kind, Advice;
        public int Count;

        // kinds: 이유별 횟수, 많은 것부터. 다른 이유와 횟수가 같으면 어느 쪽이라고 말하지 않는다 (null).
        // 이 PC 탓이 아닌 튐은 이유가 나뉘어 있어도(늦어짐과 손실) 같은 구간이면 한데 세어 견준다.
        public static OwnCause Of(List<KeyValuePair<string, int>> kinds, List<SpikeEvent> events)
        {
            if (kinds.Count == 0) return null;
            int top = kinds[0].Value;
            if (kinds.Exists(kv => kv.Value == top && !SpikeKinds.FromPc(kv.Key))) return null;
            string kind = kinds[0].Key;
            int mine = events.Count(e => e.Kind == kind);
            if (events.Where(e => !SpikeKinds.FromPc(e.Kind)).GroupBy(e => e.Cat).Any(g => g.Count() >= mine)) return null;
            // 조치는 가장 자주 의심된 프로그램의 것으로. 마지막에 한 번 나온 프로그램을 멈추라고 하면 엉뚱하다.
            string suspect = events.Where(e => e.Kind == kind && e.Suspect.Length > 0).GroupBy(e => e.Suspect).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
            SpikeEvent last = events.FindLast(e => e.Kind == kind && (suspect == null || e.Suspect == suspect));
            string[] advice = last == null ? null : last.Facts.Find(f => f[0] == "조치");
            return advice == null ? null : new OwnCause { Kind = kind, Count = top, Advice = advice[1] };
        }
    }

    enum StepState { Todo, Done, Info }

    sealed class GuideStep
    {
        public StepState State;
        public string Text;

        public GuideStep(StepState state, string text)
        {
            State = state;
            Text = text;
        }
    }

    enum Fixability { Yes, Partly, No }

    // 튐 해결 가이드 한 장: 이유 하나와 할 일.
    sealed class GuideItem
    {
        public string Kind;
        public int Count, Total;
        public Fixability Fix;
        public string Why = "";
        public string Meta = "";   // 의심 프로그램, 몰린 시간대 (없으면 "")
        public readonly List<GuideStep> Steps = new List<GuideStep>();
        public bool OpensOptimize;  // 누르면 최적화 화면으로 (거기서 고칠 수 있는 항목이 있을 때)
    }

    sealed class Target
    {
        public readonly string Key;
        public string Label;
        public IPAddress Address;
        public readonly bool Local;              // 공유기/통신사 구간 (외부 서버가 아님)
        public int Ttl;                          // 0이 아니면 핑에 답하지 않는 장비라서, 외부로 가는 패킷의 TTL을 이만큼으로 줄여 잰다
        public Pinger Pinger;                    // 지난 기록을 다시 판정할 때는 없다
        public readonly RecentWindow Recent;     // 최근 10분: 평소값과 손실률
        public readonly int[] Hist = new int[1002];   // 요약 통계용: 1ms 칸별 응답 수. 마지막 칸은 응답 제한 시간보다 큰 값
        public int Replies;                      // 응답 받은 횟수
        public double MaxRtt = double.NaN;       // 응답 중 가장 느린 값 (칸에 넣을 때 잘리지 않은 값)
        public int Sent;
        public int Lost;
        public double Rtt = double.NaN;          // NaN = 손실
        public double Usual = double.NaN;        // 평소값 (이번 샘플을 넣기 전)
        public double Excess = double.NaN;       // 평소보다 늘어난 ms. NaN = 기준값 없음, +무한대 = 손실
        public double Jitter;                    // 핑이 매번 얼마나 달라지는지 (ms, 최근 값에 무게)
        public bool Spike;
        public int Silent;                       // (다른) 외부 서버는 응답하는데 이 대상만 연달아 응답이 없던 횟수
        public int SentBefore, RepliesBefore;    // 지금 연결로 옮겨 오기 전까지의 횟수
        public bool NoReply;                     // 지금 연결에서 한 번도 응답하지 않음 (판정에서 빼고, 기다리지 않고 드문드문 보낸다)
        public double NextProbe;                 // NoReply일 때 다음에 보낼 시각 (clock 초)
        public Finding NoReplyFinding;

        public Target(string key, string label, IPAddress address, bool local, int ttl, int intervalMs)
        {
            Key = key;
            Label = label;
            Address = address;
            Local = local;
            Ttl = ttl;
            Recent = new RecentWindow(intervalMs);
        }

        // 지금 연결에서 한 번이라도 응답했다.
        public bool Replied { get { return Replies > RepliesBefore; } }
    }

    // 바로 고치기 한 줄 (최적화 화면과 알림이 같이 쓴다)
    sealed class FixItem
    {
        public string Kind, Title, Desc;
        public bool NeedAdmin;
        public bool OpensSettings;   // 직접 고치지 않고 윈도우 설정 화면을 연다
    }

    // 바로 고치기와 공유기 도우미가 쓰는 정보 (마지막 점검 기준).
    sealed class FixInfo
    {
        public bool Checked;
        public string AdapterName;                                   // 랜카드 연결 이름 (예: 이더넷 2)
        public List<string> PowerKeywords = new List<string>();      // 켜져 있는 절전 항목의 레지스트리 키워드
        public string PowerText = "";                                // 화면에 보일 이름=값 목록
        public bool PowerMgmtOn;                                     // '전원을 절약하기 위해 끌 수 있음' 켜짐
        public bool DoInternet;                                      // 전송 최적화가 인터넷 업로드 허용
        public bool GameBarRecording;                                // Xbox Game Bar 백그라운드 녹화 켜짐 (관리자 권한 없이 고칠 수 있음)
        public string RefreshText;                                   // 최대 주사율이 아닌 모니터 (예: 주 모니터 60Hz (144Hz 가능)), 없으면 null
        public bool MouseAccel;                                      // 마우스 가속(포인터 정확도 높이기) 켜짐
        public bool WinGameModeOff;                                  // 윈도우 게임 모드 꺼짐
        public bool UsbNic;                                          // USB 랜 어댑터
        public long LinkMbps;                                        // 유선 링크 속도 (모르면 0)
        public bool PowerRead;                                       // 랜카드 절전 설정을 실제로 읽었는지 (못 읽었으면 '꺼짐'이라고 하지 않는다)
        public bool DoRead;                                          // 전송 최적화 설정을 실제로 읽었는지
        public string NicName, NicDescription, Ip, Mac, Gateway;
        List<FixItem> items;   // Items()가 한 번 만들어 두는 목록

        // PC 설정 항목만 새로 읽은 값으로 바꾼 복사본 (랜카드·인터넷 쪽 결과는 그대로). 만든 뒤에는 고치지 않는 객체라 복사한다.
        public FixInfo WithPc(FixInfo pc)
        {
            var c = (FixInfo)MemberwiseClone();
            c.items = null;   // 복사본은 PC 설정 값이 달라서 목록을 새로 만들어야 한다
            c.RefreshText = pc.RefreshText;
            c.MouseAccel = pc.MouseAccel;
            c.WinGameModeOff = pc.WinGameModeOff;
            c.GameBarRecording = pc.GameBarRecording;
            return c;
        }

        // 고칠 항목. 게임에 바로 느껴지는 것부터.
        // 한 번 만든 목록을 여러 곳이 같이 쓰므로 읽기만 하고 고치지 않는다.
        public List<FixItem> Items()
        {
            List<FixItem> made = items;
            if (made != null) return made;
            var list = new List<FixItem>();
            if (!Checked) return list;   // 점검 전 객체는 나중에 채워질 수 있어서 기억해 두지 않는다
            if (RefreshText != null)
                list.Add(new FixItem { Kind = "refresh", Title = "모니터 주사율 올리기", Desc = RefreshText + " · 윈도우 설정에서 바꿔요", OpensSettings = true });
            if (MouseAccel)
                list.Add(new FixItem { Kind = "mouse", Title = "마우스 가속 끄기", Desc = "손을 움직인 만큼만 움직여요 · 마우스 설정에서 되돌릴 수 있어요" });
            if (WinGameModeOff)
                list.Add(new FixItem { Kind = "wingamemode", Title = "윈도우 게임 모드 켜기", Desc = "게임 중 업데이트의 드라이버 설치·다시 시작 알림을 막아요" });
            if (GameBarRecording)
                list.Add(new FixItem { Kind = "gamebar", Title = "게임 바 백그라운드 녹화 끄기", Desc = "계속 녹화해 두느라 그래픽카드·디스크를 써요 · 직접 녹화는 그대로" });
            if (PowerKeywords.Count > 0 || PowerMgmtOn)
            {
                string what = PowerKeywords.Count > 0 ? PowerText : "";
                if (PowerMgmtOn) what += (what.Length > 0 ? ", " : "") + "전원 관리";
                list.Add(new FixItem { Kind = "adapter", Title = "랜카드 절전 끄기", Desc = "인터넷이 몇 초 끊겨요 · " + what, NeedAdmin = true });
            }
            if (DoInternet)
                list.Add(new FixItem { Kind = "do", Title = "전송 최적화를 'LAN만'으로", Desc = "윈도우 업데이트 파일을 인터넷의 다른 PC로 올리지 않게", NeedAdmin = true });
            items = list;   // 다 채운 뒤에 넣어서 다른 스레드가 만들다 만 목록을 보지 않게
            return list;
        }
    }

    sealed class SpikeEvent
    {
        public DateTime Start;
        public DateTime Last;
        public int Seconds;
        public int Samples;
        public int Loss;          // 외부가 전부 응답하지 않은 샘플 수 (IsLoss면 응답 없는 핑 수)
        public Category Cat;
        public readonly Dictionary<Category, int> Cats = new Dictionary<Category, int>();
        public readonly Dictionary<string, double> Max = new Dictionary<string, double>();
        public double MaxUp;
        public double MaxDown;
        public double MaxCpu;
        public bool LinkDown;     // 튀는 동안 랜선이나 와이파이 연결 자체가 끊겨 있었다
        public bool IsLoss;       // 튐이 아니라 패킷이 띄엄띄엄 빠진 구간 (LossWatch)
        public bool NoRouter;     // 공유기 없는 연결에서 적힌 기록 (지난 기록을 읽을 때만 채운다)
        public double LossPct;
        public int RouteStart;    // 튄 순간의 경로에서 지연이 시작된 구간 번호 (알아내지 못했으면 0)
        public string RouteNote;  // 그 설명 (없으면 null)
        public string RouteText;  // 그때의 경로 전체
        public long NicErr;
        public string DoActive;
        public string GameMode;   // 튐이 시작될 때 게임 모드 상태 (꺼져 있으면 null)
        public bool TopTaken;
        public Dictionary<int, ProcSample> ProcBefore;
        public Dictionary<int, long[]> NetBefore;   // 프로그램별 [보낸, 받은] 누적 바이트 (관리자일 때만)
        public double ProcBeforeAt;
        public readonly Dictionary<string, double> BaseAt = new Dictionary<string, double>();   // 튐 직전 구간별 평소값

        // 튐 다음 샘플에서 잰 프로그램별 사용량
        public bool NetMeasured;
        public List<string> TopNet = new List<string>();
        public List<string> TopCpu = new List<string>();
        public List<string> TopDisk = new List<string>();
        public string TopUpName, TopDownName, TopCpuName;

        // 완료 시 채워진다
        public string Kind = "";       // 이유 분류 (집계용, 예: "이 PC 업로드")
        public string Headline = "";   // 목록에 보이는 한 줄 이유
        public string Suspect = "";    // 의심 프로그램 이름 (없으면 "")
        public double PeakExt = double.NaN;
        public double PeakExcess = double.NaN;   // 외부 핑이 평소보다 가장 많이 늘어난 ms
        public readonly List<string[]> Facts = new List<string[]>();   // 펼쳤을 때: [제목, 내용]
    }

    struct HistoryPoint
    {
        public DateTime Time;
        public float[] Rtt;
        public bool Spike;
    }

    sealed class SegmentStat
    {
        public string Label;
        public bool Local;
        public double Median;
        public double P95;
        public double Max;
        public double LossPct;
    }

    sealed class Summary
    {
        public DateTime Start;
        public TimeSpan Elapsed;
        public bool Wireless;
        public readonly List<SegmentStat> Segments = new List<SegmentStat>();
        public int EventCount;
        public int EventSeconds;
        public List<KeyValuePair<Category, int>> ByCat = new List<KeyValuePair<Category, int>>();
        public List<KeyValuePair<string, int>> Kinds = new List<KeyValuePair<string, int>>();
        public List<KeyValuePair<string, int>> Suspects = new List<KeyValuePair<string, int>>();
        public List<Category> Tops = new List<Category>();
        public OwnCause Own;   // 없으면 null
    }

    sealed class TargetView
    {
        public string Label;
        public string Address;
        public double Rtt;
        public double Usual;
        public double Jitter;
        public double LossPct;   // 최근 10분
        public int Sent;
        public bool Spike;
        public bool Local;
        public bool NoReply;
    }

    sealed class EngineSnapshot
    {
        public string Stage;
        public bool Paused;
        public bool Monitoring;
        public bool SpikingNow;
        public bool Wireless;
        public DateTime StartTime;
        public double SinceSpikeSec;   // 마지막으로 튄 샘플부터 지난 초 (엔진 스톱워치 기준, 튄 적이 없으면 +무한대)
        public bool Losing;            // 지금 패킷이 띄엄띄엄 빠지고 있다
        public DateTime OpenSince;     // 아직 끝나지 않아 목록에 없는 튐이나 손실 구간이 시작된 때 (없으면 DateTime.MaxValue)
        public double RaisedMs;        // 튐이 가라앉지 않고 평소값 자체가 이만큼 올라가 있다 (아니면 0)
        public TargetView[] Targets;
        public double UpKBs;
        public double DownKBs;
        public double Cpu;
        public int EventCount;
        public int WarnCount;
        public List<Category> Tops;
        public OwnCause Own;           // 가장 잦은 이유가 이 PC나 랜선에 있을 때 (아니면 null)
        public List<string[]> PathNodes;
        public string PathNote;
        public DateTime ChecksAt;
        public int FindingsVersion;
        public string NetUsageNote;   // 프로그램별 인터넷 사용량을 못 잴 때 이유 (재고 있으면 null)
    }

    static class Fmt
    {
        public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static string Ms(double v)
        {
            return double.IsNaN(v) ? "-" : Math.Round(v).ToString("0", Inv) + "ms";
        }

        public static string Rate(double kbs)
        {
            return kbs >= 1024 ? (kbs / 1024).ToString("0.0", Inv) + "MB/s" : kbs.ToString("0", Inv) + "KB/s";
        }

        public static string Duration(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            return ((int)t.TotalHours).ToString("00") + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00");
        }

        // "45초", "12분", "3시간 20분"
        public static string Span(double seconds)
        {
            int s = (int)Math.Max(0, Math.Round(seconds));
            if (s < 60) return s + "초";
            int m = s / 60;
            if (m < 60) return m + "분" + (m < 10 && s % 60 > 0 ? " " + s % 60 + "초" : "");
            return m / 60 + "시간" + (m % 60 > 0 ? " " + m % 60 + "분" : "");
        }

        // 목록에 보일 시각. 오늘이 아니면 날짜를 붙인다 (며칠씩 켜 두면 시각만으로는 언제인지 알 수 없다).
        public static string When(DateTime t)
        {
            return t.ToString(t.Date == DateTime.Today ? "HH:mm:ss" : "M/d HH:mm", Inv);
        }
    }
}
