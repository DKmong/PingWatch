using System;
using System.Collections.Generic;
using System.Globalization;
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

        public static string Name(Category c)
        {
            if (NoRouter)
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

        public static string Short(Category c)
        {
            if (NoRouter)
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

        public static string Advice(Category c, bool wireless)
        {
            if (NoRouter)
            {
                switch (c)
                {
                    case Category.Local:
                        return wireless
                            ? "와이파이 구간 문제예요. 유선 연결이 가장 확실해요."
                            : "랜카드 절전 끄기, 랜 케이블 교체, 모뎀 재부팅. 그래도 반복되면 통신사 회선 문제이니 이 로그로 AS를 요청하세요.";
                    case Category.Line:
                        return "집에서 고칠 수 있는 구간이 아니에요. 반복되면 이 로그로 통신사에 문의하세요.";
                    case Category.Beyond:
                        return "집에서 고칠 수 있는 구간이 아니에요. 특정 시간대에 반복되면 통신사에 문의하세요.";
                    default:
                        return "집에서 확인할 수 있는 것은 모뎀과 케이블뿐이에요. 반복되면 통신사에 문의하세요.";
                }
            }
            switch (c)
            {
                case Category.Local:
                    return wireless
                        ? "와이파이 구간 문제예요. 유선 연결이 가장 확실하고, 안 되면 5GHz로 공유기 가까이에서 쓰세요."
                        : "랜카드 절전 끄기, 랜 케이블과 공유기 포트 교체, 공유기 재부팅. 재부팅 후에도 반복되면 공유기 노후/과열을 의심하세요.";
                case Category.Line:
                    return "같은 회선의 다른 기기(PC, 폰, TV, 콘솔) 업/다운로드를 확인하세요. 아무도 안 쓰는데 튀면 통신사 회선 문제이니 이 로그로 AS를 요청하세요.";
                case Category.Beyond:
                    return "집에서 고칠 수 있는 구간이 아니에요. 특정 시간대에 반복되면 통신사에 문의하세요.";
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
        public string Key;
        public string Label;
        public IPAddress Address;
        public bool Local;                       // 공유기/통신사 구간 (외부 서버가 아님)
        public readonly Ping Pinger = new Ping();
        public readonly List<double> Base = new List<double>();  // 평소값 계산용 최근 샘플
        public int[] Hist;                       // 요약 통계용: 1ms 칸별 응답 수 (핑 응답 시간은 정수 ms라 정렬한 것과 같은 값이 나온다)
        public int Replies;                      // 응답 받은 횟수
        public double MaxRtt = double.NaN;       // 응답 중 가장 느린 값 (칸에 넣을 때 잘리지 않은 값)
        public int Sent;
        public int Lost;
        public double Rtt = double.NaN;          // NaN = 손실
        public double Median = double.NaN;
        public double Excess = double.NaN;       // 평소보다 늘어난 ms. NaN = 기준값 없음, +무한대 = 손실
        public bool Spike;
        public bool NoReply;                     // 외부 서버가 한 번도 응답하지 않음 (판정에서 제외)
        public Finding NoReplyFinding;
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
        public string NicName, Ip, Mac, Gateway;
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
                list.Add(new FixItem { Kind = "refresh", Title = "모니터 주사율 올리기", Desc = RefreshText + " · 윈도우 디스플레이 설정에서 바꿔요", OpensSettings = true });
            if (MouseAccel)
                list.Add(new FixItem { Kind = "mouse", Title = "마우스 가속 끄기", Desc = "손을 같은 만큼 움직이면 늘 같은 거리로 · 마우스 설정에서 다시 켤 수 있어요" });
            if (WinGameModeOff)
                list.Add(new FixItem { Kind = "wingamemode", Title = "윈도우 게임 모드 켜기", Desc = "게임 중 업데이트의 드라이버 설치·다시 시작 알림을 막아요" });
            if (GameBarRecording)
                list.Add(new FixItem { Kind = "gamebar", Title = "게임 바 백그라운드 녹화 끄기", Desc = "계속 녹화해 두느라 그래픽카드·디스크를 써요 · 직접 녹화는 그대로" });
            if (PowerKeywords.Count > 0 || PowerMgmtOn)
            {
                string what = PowerKeywords.Count > 0 ? PowerText : "";
                if (PowerMgmtOn) what += (what.Length > 0 ? ", " : "") + "전원 관리";
                list.Add(new FixItem { Kind = "adapter", Title = "랜카드 절전 끄기", Desc = what + " · 인터넷이 몇 초 끊겨요", NeedAdmin = true });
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
        public int Quiet;
        public int Loss;
        public Category Cat;
        public readonly Dictionary<Category, int> Cats = new Dictionary<Category, int>();
        public readonly Dictionary<string, double> Max = new Dictionary<string, double>();
        public double MaxUp;
        public double MaxDown;
        public double MaxCpu;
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
        public double TopUpRate, TopDownRate, TopCpuPct;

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
    }

    sealed class TargetView
    {
        public string Label;
        public string Address;
        public double Rtt;
        public double Median;
        public double LossPct;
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
        public TargetView[] Targets;
        public double UpKBs;
        public double DownKBs;
        public double Cpu;
        public int EventCount;
        public int WarnCount;
        public List<Category> Tops;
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
    }
}
