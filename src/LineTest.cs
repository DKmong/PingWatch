using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;

namespace PingWatch
{
    sealed class LineTestResult
    {
        // 어디서 쟀는지. 검사를 시작하기 전에 채운다.
        public string Net = "";                    // 네트워크의 부호 (MonitorEngine.NetId)
        public bool Wireless, NoRouter;
        public long LinkMbps;                      // 랜카드의 링크 속도 (모르면 0)

        public DateTime At;
        public string Error;                       // 못 쟀으면 사용자에게 보여 줄 이유
        public double DownMbps = double.NaN, UpMbps = double.NaN;
        public double Idle = double.NaN, Down = double.NaN, Up = double.NaN;   // 외부 핑의 중앙값: 쉴 때, 내려받는 동안, 올리는 동안
        public double Usual = double.NaN;          // 감시에서 알고 있는 평소 핑 (모르면 NaN)

        // 검사를 시작하기 전부터 핑이 높았다. 이미 누가 회선을 쓰고 있어서, 속도도 늘어난 핑도 이 회선의 값이 아니다.
        public bool Crowded { get { return Error == null && Idle - Usual >= 30; } }

        // 회선을 꽉 채웠을 때 늘어난 핑 (둘 가운데 큰 쪽).
        public double Rise
        {
            get
            {
                double d = double.IsNaN(Down) ? 0 : Down - Idle, u = double.IsNaN(Up) ? 0 : Up - Idle;
                return Math.Max(0, Math.Max(d, u));
            }
        }

        public bool NeedsQos { get { return Error == null && !Crowded && Rise >= 30; } }

        // 잰 속도가 인터넷 회선이 아니라 이 PC의 연결(와이파이, 랜카드 링크)에 막힌 것일 수 있다.
        // 그 값을 공유기의 전체 대역폭으로 넣으면 다른 기기의 속도까지 깎인다.
        public bool OwnLimit { get { return Wireless || (LinkMbps > 0 && Math.Max(DownMbps, UpMbps) >= 0.8 * LinkMbps); } }

        // 공유기 QoS에 넣을 숫자를 말할 수 있다.
        public bool HasQos { get { return Error == null && !Crowded && !NoRouter && !OwnLimit; } }

        // 공유기 QoS의 '전체 대역폭'에 넣을 값: 실제 속도보다 조금 낮아야 줄 서기가 통신사 장비가 아니라 공유기에서 일어나 순서를 정할 수 있다.
        public static int Qos(double mbps)
        {
            return Math.Max(1, (int)(mbps * 0.9));
        }

        public static string Speed(double mbps)
        {
            return double.IsNaN(mbps) ? "-" : mbps.ToString(mbps < 10 ? "0.0" : "0", Fmt.Inv) + "Mbps";
        }
    }

    // 회선을 잠깐 꽉 채워 속도와 그때의 핑을 잰다. 다운로드나 업로드를 하는 동안 핑이 얼마나 늘어나는지(버퍼블로트)가
    // 집에서 고칠 수 있는 튐인지를 가르고, 공유기 QoS에 넣을 숫자도 여기서 나온다.
    // Cloudflare의 공개 속도 측정 서버를 쓴다. 사용자가 누를 때만 하고, 방향마다 8초 또는 500MB까지만 주고받는다.
    sealed class LineTest
    {
        public enum Step { Idle, Download, Upload, Done }

        const string Server = "https://speed.cloudflare.com/";
        const int IdleMs = 3000, LoadMs = 8000, WarmMs = 2000, RestMs = 1500, PingEveryMs = 200, PingTimeoutMs = 1000;
        const int Streams = 6;
        const long MaxBytes = 500L * 1024 * 1024;
        const long MinBytes = 200 * 1000;          // 한 방향에서 이만큼도 주고받지 못했으면 회선을 채운 적이 없는 것이다
        const int ChunkBytes = 50 * 1000 * 1000;

        readonly IPAddress target;
        readonly int ifIndex;
        readonly LineTestResult r;
        volatile bool cancelled, pinging;

        // 진행 상황 (화면이 읽는다)
        public volatile Step Now = Step.Idle;
        public float LiveMbps, LivePing = float.NaN, Progress;

        readonly object gate = new object();
        readonly List<double> pings = new List<double>();   // 지금 단계의 응답 시간. 응답이 없던 것은 제한 시간만큼 늦은 것으로 센다 (gate 아래)
        readonly List<HttpWebRequest> open = new List<HttpWebRequest>();   // 돌고 있는 요청 (gate 아래)
        volatile bool pumping;
        int failures;
        long moved;         // 이번 방향에서 검사 서버와 실제로 주고받은 양
        bool refused;       // 서버가 요청을 막았다 (gate 아래)

        // r: 어디서 재는지와 그 서버의 평소 핑을 채워 둔 결과. 나머지는 Run이 채운다.
        public LineTest(IPAddress target, int ifIndex, LineTestResult r)
        {
            this.target = target;
            this.ifIndex = ifIndex;
            this.r = r;
        }

        public void Cancel()
        {
            cancelled = true;
            StopPumps();
        }

        // 스레드 하나를 통째로 쓴다 (20초쯤). 예외를 내지 않는다. 취소했으면 null.
        public LineTestResult Run()
        {
            r.At = DateTime.Now;
            pinging = true;
            var pinger = new Thread(() =>
            {
                using (var p = new Pinger(0))
                {
                    while (pinging)
                    {
                        double rtt;
                        int start = Environment.TickCount;
                        p.Send(target, PingTimeoutMs);
                        p.Take(PingTimeoutMs + 500, out rtt);
                        LivePing = (float)rtt;
                        lock (gate) pings.Add(double.IsNaN(rtt) ? PingTimeoutMs : rtt);
                        int left = PingEveryMs - unchecked(Environment.TickCount - start);
                        if (left > 0) Thread.Sleep(left);
                    }
                }
            });
            pinger.IsBackground = true;
            pinger.Start();
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                Wait(IdleMs, 0f, 0.14f);
                r.Idle = TakePing();
                if (!(r.Idle < PingTimeoutMs)) r.Error = "외부 서버가 핑에 응답하지 않아서 검사하지 못했어요";
                if (r.Error == null) Load(Step.Download, 0.14f, 0.5f);
                if (r.Error == null && !cancelled)
                {
                    Wait(RestMs, 0.5f, 0.57f);   // 쌓여 있던 것이 빠질 때까지
                    TakePing();
                    Load(Step.Upload, 0.57f, 1f);
                }
            }
            catch (Exception ex) { r.Error = "검사하지 못했어요: " + ex.Message; }
            finally
            {
                pinging = false;
                StopPumps();
                Now = Step.Done;
                LiveMbps = 0;
            }
            return cancelled ? null : r;
        }

        void Wait(int ms, float from, float to)
        {
            int start = Environment.TickCount;
            while (!cancelled)
            {
                int passed = unchecked(Environment.TickCount - start);
                if (passed >= ms) return;
                Progress = from + (to - from) * passed / ms;
                Thread.Sleep(50);
            }
        }

        // 모아 둔 핑의 중앙값을 돌려주고 비운다.
        double TakePing()
        {
            lock (gate)
            {
                if (pings.Count == 0) return double.NaN;
                pings.Sort();
                double v = pings[pings.Count / 2];
                pings.Clear();
                return v;
            }
        }

        // 한 방향으로 회선을 채운다. 속도는 랜카드 통계로 잰다: 앱이 넘긴 양은 윈도우의 버퍼에 쌓인 것까지 세어서 부풀려진다.
        void Load(Step step, float from, float to)
        {
            bool up = step == Step.Upload;
            Now = step;
            failures = 0;
            Interlocked.Exchange(ref moved, 0);
            pumping = true;
            for (int i = 0; i < Streams; i++)
            {
                var t = new Thread(() => Pump(up));
                t.IsBackground = true;
                t.Start();
            }
            int start = Environment.TickCount, warmAt = 0, lastAt = start;
            long first = Bytes(up), warm = 0, last = first;
            bool warmed = false;
            while (!cancelled)
            {
                Thread.Sleep(100);
                int now = Environment.TickCount, passed = unchecked(now - start);
                long bytes = Bytes(up);
                int since = unchecked(now - lastAt);
                if (since >= 400)
                {
                    LiveMbps = (float)((bytes - last) * 8 / 1000.0 / since);
                    last = bytes;
                    lastAt = now;
                }
                Progress = from + (to - from) * Math.Min(1f, passed / (float)LoadMs);
                if (!warmed && passed >= WarmMs)
                {
                    // 연결을 맺고 속도가 붙는 동안은 빼고 잰다.
                    warmed = true;
                    warm = bytes;
                    warmAt = now;
                    TakePing();
                    if (Thread.VolatileRead(ref failures) >= Streams) break;
                }
                if (passed >= LoadMs || (warmed && bytes - first > MaxBytes && unchecked(now - warmAt) >= 1000)) break;
            }
            int end = Environment.TickCount;
            double mbps = warmed && end != warmAt ? (Bytes(up) - warm) * 8 / 1000.0 / unchecked(end - warmAt) : 0;
            double ping = TakePing();
            StopPumps();
            if (cancelled) return;
            // 검사 서버와 주고받은 것이 거의 없으면 '꽉 채워도 멀쩡하다'고 할 수 없다. 랜카드 통계에는 다른 프로그램의 통신도 잡히므로 직접 센 양으로 가린다.
            bool blocked;
            lock (gate) blocked = refused;
            // 올리기는 윈도우의 버퍼에 쌓이기만 해도 보낸 것으로 세어지므로 랜카드를 지난 양도 함께 본다.
            if (blocked || Math.Min(Interlocked.Read(ref moved), Bytes(up) - first) < MinBytes)
            {
                r.Error = blocked ? "검사 서버가 요청을 잠시 막았어요. 몇 분 뒤에 다시 해 주세요" : "검사 서버(speed.cloudflare.com)에 연결하지 못했어요";
                return;
            }
            if (up)
            {
                r.UpMbps = mbps;
                r.Up = ping;
            }
            else
            {
                r.DownMbps = mbps;
                r.Down = ping;
            }
        }

        long Bytes(bool up)
        {
            LinkStats s = Native.Link(ifIndex);
            return up ? s.Sent : s.Received;
        }

        // 연결 하나로 끝없이 주고받는다. 단계가 끝나면 StopPumps가 요청을 끊는다.
        void Pump(bool up)
        {
            var buf = new byte[64 * 1024];
            if (up) new Random(Thread.CurrentThread.ManagedThreadId).NextBytes(buf);
            while (pumping && !cancelled)
            {
                HttpWebRequest req = null;
                try
                {
                    req = (HttpWebRequest)WebRequest.Create(Server + (up ? "__up" : "__down?bytes=" + ChunkBytes));
                    req.ServicePoint.ConnectionLimit = Streams * 2;
                    req.ServicePoint.Expect100Continue = false;
                    req.UserAgent = "PingWatch/" + AppVersion.Text;
                    req.Timeout = req.ReadWriteTimeout = 10000;
                    lock (gate)
                    {
                        if (!pumping) return;
                        open.Add(req);
                    }
                    if (up)
                    {
                        req.Method = "POST";
                        req.ContentType = "application/octet-stream";
                        req.ContentLength = ChunkBytes;
                        req.AllowWriteStreamBuffering = false;
                        using (Stream s = req.GetRequestStream())
                        {
                            for (int left = ChunkBytes; left > 0 && pumping; left -= buf.Length)
                            {
                                s.Write(buf, 0, Math.Min(left, buf.Length));
                                Interlocked.Add(ref moved, Math.Min(left, buf.Length));
                            }
                        }
                        using (req.GetResponse()) { }
                    }
                    else
                    {
                        using (WebResponse resp = req.GetResponse())
                        using (Stream s = resp.GetResponseStream())
                        {
                            int n;
                            while (pumping && (n = s.Read(buf, 0, buf.Length)) > 0) Interlocked.Add(ref moved, n);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // 단계가 끝나 우리가 끊은 것은 실패가 아니다.
                    if (!pumping || cancelled) return;
                    var web = ex as WebException;
                    var resp = web == null ? null : web.Response as HttpWebResponse;
                    if (resp != null)
                    {
                        lock (gate) refused |= (int)resp.StatusCode == 429 || (int)resp.StatusCode == 403;
                        resp.Close();
                    }
                    Interlocked.Increment(ref failures);
                    Thread.Sleep(300);
                }
                finally
                {
                    if (req != null) lock (gate) open.Remove(req);
                }
            }
        }

        void StopPumps()
        {
            HttpWebRequest[] all;
            lock (gate)
            {
                pumping = false;
                all = open.ToArray();
            }
            foreach (HttpWebRequest req in all)
            {
                try { req.Abort(); }
                catch { }
            }
        }
    }
}
