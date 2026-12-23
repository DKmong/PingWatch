using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace PingWatch
{
    // TTL을 정해 보내고 'TTL이 다 됐다'는 응답까지의 시간을 잰다 (tracert와 같은 방법). IPv4만.
    // .NET의 Ping은 그 응답의 시간을 0으로 돌려줘서 윈도우 함수를 직접 부른다.
    sealed class TtlProbe : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct IP_OPTION_INFORMATION
        {
            public byte Ttl, Tos, Flags, OptionsSize;
            public IntPtr OptionsData;
        }

        [DllImport("iphlpapi.dll")]
        static extern IntPtr IcmpCreateFile();

        [DllImport("iphlpapi.dll")]
        static extern bool IcmpCloseHandle(IntPtr handle);

        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern uint IcmpSendEcho2(IntPtr handle, SafeWaitHandle done, IntPtr apcRoutine, IntPtr apcContext, uint to, IntPtr data, ushort size,
            ref IP_OPTION_INFORMATION options, IntPtr reply, uint replySize, uint timeout);

        const int DataSize = 32, ReplySize = 256;
        const int ErrorIoPending = 997, StatusTimedOut = 11010, StatusTtlExpired = 11013;
        const byte DontFragment = 2;

        readonly ManualResetEvent done = new ManualResetEvent(false);
        IntPtr handle, buffer;   // buffer: 응답 자리 뒤에 보낼 내용
        bool pending;

        public TtlProbe()
        {
            handle = IcmpCreateFile();
            if (handle == new IntPtr(-1)) handle = IntPtr.Zero;
            buffer = Marshal.AllocHGlobal(ReplySize + DataSize);
            Marshal.Copy(new byte[ReplySize + DataSize], 0, buffer, ReplySize + DataSize);
        }

        // 보냈으면 true. 앞서 보낸 것이 아직 안 끝났거나 보낼 수 없으면 false.
        public bool Send(IPAddress to, int ttl, int timeoutMs)
        {
            if (handle == IntPtr.Zero || pending || to.AddressFamily != AddressFamily.InterNetwork) return false;
            var options = new IP_OPTION_INFORMATION();
            options.Ttl = (byte)ttl;
            options.Flags = DontFragment;
            Marshal.WriteInt32(buffer, 4, StatusTimedOut);
            done.Reset();
            uint n = IcmpSendEcho2(handle, done.SafeWaitHandle, IntPtr.Zero, IntPtr.Zero, BitConverter.ToUInt32(to.GetAddressBytes(), 0),
                new IntPtr(buffer.ToInt64() + ReplySize), DataSize, ref options, buffer, ReplySize, (uint)timeoutMs);
            pending = n != 0 || Marshal.GetLastWin32Error() == ErrorIoPending;
            return pending;
        }

        // 응답을 기다린다. 시간 안에 결과가 정해지면 true (응답이 없었으면 from이 null). reached: 목적지가 직접 답했다.
        public bool Take(int waitMs, out IPAddress from, out double rtt, out bool reached)
        {
            from = null;
            rtt = double.NaN;
            reached = false;
            if (!pending) return true;
            if (!done.WaitOne(waitMs)) return false;
            pending = false;
            // ICMP_ECHO_REPLY: 주소, 상태, 응답 시간(ms)이 4바이트씩
            int status = Marshal.ReadInt32(buffer, 4);
            if (status != 0 && status != StatusTtlExpired) return true;
            from = new IPAddress((uint)Marshal.ReadInt32(buffer, 0));
            rtt = (uint)Marshal.ReadInt32(buffer, 8);
            reached = status == 0;
            return true;
        }

        public void Dispose()
        {
            // 윈도우가 아직 이 자리에 응답을 쓸 수 있으면 풀지 않는다 (제한 시간이 지나면 끝나므로 보통은 바로 풀린다).
            if (pending && !done.WaitOne(2000)) return;
            pending = false;
            if (handle != IntPtr.Zero) IcmpCloseHandle(handle);
            handle = IntPtr.Zero;
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            buffer = IntPtr.Zero;
            done.Dispose();
        }
    }

    // 감시 대상 하나에 되풀이해 핑을 보낸다. 핑에는 답하지 않지만 'TTL이 다 됐다'는 응답은 돌려주는 공유기·통신사 장비는
    // 외부 서버로 가는 패킷의 TTL을 그 구간까지로 줄여서 잰다.
    sealed class Pinger : IDisposable
    {
        readonly Ping ping;
        readonly TtlProbe probe;
        readonly int ttl;
        Task<PingReply> task;

        // ttl 0 = 대상에게 직접 보낸다
        public Pinger(int ttl)
        {
            this.ttl = ttl;
            if (ttl > 0) probe = new TtlProbe();
            else ping = new Ping();
        }

        // 앞서 보낸 것의 결과를 아직 가져가지 않았으면 부르지 않는다.
        public void Send(IPAddress to, int timeoutMs)
        {
            if (probe != null)
            {
                probe.Send(to, ttl, timeoutMs);
                return;
            }
            try { task = ping.SendPingAsync(to, timeoutMs); }
            catch { task = null; }   // 연결이 없으면 바로 실패한다. 손실로 센다
        }

        // 결과가 정해졌으면 true. rtt가 NaN이면 응답이 없었다.
        public bool Take(int waitMs, out double rtt)
        {
            rtt = double.NaN;
            if (probe != null)
            {
                IPAddress from;
                bool reached;
                return probe.Take(waitMs, out from, out rtt, out reached);
            }
            if (task == null) return true;
            try
            {
                if (!task.Wait(waitMs)) return false;
                if (task.Result.Status == IPStatus.Success) rtt = task.Result.RoundtripTime;
            }
            catch { }
            task = null;
            return true;
        }

        public void Dispose()
        {
            if (probe != null) probe.Dispose();
            if (ping != null) ping.Dispose();
        }
    }

    // 외부로 가는 길의 장비 하나.
    sealed class RouteHop
    {
        public int Ttl;
        public IPAddress Address;          // 응답이 없었으면 null
        public double Rtt = double.NaN;
        public bool Reached;               // 목적지

        public override string ToString()
        {
            return Ttl + ") " + (Address == null ? "응답 없음" : Address + " " + Fmt.Ms(Rtt));
        }
    }

    // 외부까지의 경로를 한꺼번에 잰다. 모든 구간에 같은 순간 보내므로 1초면 끝나고, 튀는 순간의 모습이 그대로 찍힌다.
    static class RouteTrace
    {
        const int MaxHops = 24, TimeoutMs = 1000;

        // least: 여러 번 잰 값 중 가장 빠른 것을 쓴다 (평소 모습). 아니면 처음 응답을 쓰고, 다음 회차는 응답 없던 구간만 채운다 (지금 모습).
        // 목적지에 닿지 못했으면 마지막으로 응답한 장비까지만 돌려준다. 예외를 내지 않는다.
        public static RouteHop[] Run(IPAddress dest, int rounds, bool least, Func<bool> cancel)
        {
            if (dest.AddressFamily != AddressFamily.InterNetwork) return new RouteHop[0];
            var probes = new TtlProbe[MaxHops];
            var hops = new RouteHop[MaxHops];
            int end = MaxHops;
            try
            {
                for (int i = 0; i < MaxHops; i++)
                {
                    probes[i] = new TtlProbe();
                    hops[i] = new RouteHop { Ttl = i + 1 };
                }
                for (int round = 0; round < rounds && !cancel(); round++)
                {
                    int count = end;
                    for (int i = 0; i < count; i++) probes[i].Send(dest, i + 1, TimeoutMs);
                    for (int i = 0; i < count; i++)
                    {
                        IPAddress from;
                        double rtt;
                        bool reached;
                        if (!probes[i].Take(TimeoutMs + 500, out from, out rtt, out reached) || from == null) continue;
                        RouteHop h = hops[i];
                        if (h.Address == null || (least && rtt < h.Rtt))
                        {
                            h.Address = from;
                            h.Rtt = rtt;
                        }
                        if (!reached) continue;
                        h.Reached = true;
                        if (i + 1 < end) end = i + 1;
                    }
                }
            }
            catch { }
            finally
            {
                foreach (TtlProbe p in probes) if (p != null) p.Dispose();
            }
            while (end > 0 && hops[end - 1].Address == null) end--;
            return hops.Take(end).ToArray();
        }
    }

    // 평소 경로의 구간별 응답 시간을 기억해 두고, 튀는 순간에 다시 재서 지연이 몇 번째 구간부터 시작됐는지 찾는다.
    // '통신사 너머'라고만 하면 통신사 망 안인지 그 밖인지 알 수 없다.
    sealed class RouteWatch
    {
        const int Keep = 5;
        readonly object gate = new object();
        readonly List<RouteHop[]> calm = new List<RouteHop[]>();   // 조용할 때 잰 최근 경로들
        IPAddress dest;      // 이 서버까지의 경로를 잰다
        int era;             // 네트워크나 목적지가 바뀔 때마다 올라간다. 바뀌기 전에 재기 시작한 것을 섞지 않으려고
        int busy;

        public int Learned { get { lock (gate) return calm.Count; } }
        public IPAddress Dest { get { lock (gate) return dest; } }

        // 새 네트워크에서 시작할 때. to: 목적지로 삼을 서버. packed: 그 네트워크에서 지난번에 적어 둔 평소 경로 (없으면 ""). 있으면 그 경로의 목적지를 이어 쓴다.
        // 혼잡할 때 앱을 켜면 조용한 경로를 잴 기회가 없어서, 지난번 것으로 시작한다.
        public void Reset(IPAddress to, string packed)
        {
            RouteHop[] r = Unpack(packed);
            lock (gate)
            {
                era++;
                calm.Clear();
                dest = to;
                if (r.Length == 0) return;
                calm.Add(r);
                dest = r[r.Length - 1].Address;
            }
        }

        // 기록 파일에 적을 한 줄: "주소:응답시간/주소:응답시간/-/..."
        public static string Pack(RouteHop[] route)
        {
            return string.Join("/", route.Select(h => h.Address == null ? "-" : h.Address + ":" + h.Rtt.ToString("0", Fmt.Inv)));
        }

        static RouteHop[] Unpack(string text)
        {
            if (text.Length == 0 || text.EndsWith("-", StringComparison.Ordinal)) return new RouteHop[0];
            string[] parts = text.Split('/');
            var route = new RouteHop[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                route[i] = new RouteHop { Ttl = i + 1, Reached = i == parts.Length - 1 };   // 목적지까지 닿은 경로만 적는다
                int colon = parts[i].IndexOf(':');
                if (colon < 0) continue;
                double rtt;
                if (!IPAddress.TryParse(parts[i].Substring(0, colon), out route[i].Address) ||
                    !double.TryParse(parts[i].Substring(colon + 1), System.Globalization.NumberStyles.Float, Fmt.Inv, out rtt)) return new RouteHop[0];
                route[i].Rtt = rtt;
            }
            return route;
        }

        // 조용할 때 부른다. 스레드 풀에서 돈다.
        public void Learn(Func<bool> cancel)
        {
            IPAddress to;
            int from;
            lock (gate)
            {
                to = dest;
                from = era;
            }
            Queue(delegate
            {
                RouteHop[] r = RouteTrace.Run(to, 3, true, cancel);
                // 목적지까지 닿지 못한 것은 평소 모습이 아니다.
                if (r.Length == 0 || !r[r.Length - 1].Reached || cancel()) return;
                lock (gate)
                {
                    if (from != era) return;
                    calm.Add(r);
                    if (calm.Count > Keep) calm.RemoveAt(0);
                }
            });
        }

        // 튀는 순간에 부른다. 결과는 스레드 풀에서 done으로 알린다 (지금 경로, 평소 경로).
        public void Capture(Func<bool> cancel, Action<RouteHop[], RouteHop[]> done)
        {
            IPAddress to;
            int from;
            lock (gate)
            {
                to = dest;
                from = era;
            }
            Queue(delegate
            {
                RouteHop[] r = RouteTrace.Run(to, 2, false, cancel), usual;
                lock (gate)
                {
                    if (from != era) return;
                    usual = Usual();
                }
                if (r.Length > 0 && !cancel()) done(r, usual);
            });
        }

        // 한 번에 하나만 돈다. 스레드 풀에서 예외가 새면 앱 전체가 꺼지므로 모두 막는다.
        void Queue(Action work)
        {
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
            try
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { work(); }
                    catch { }
                    finally { Interlocked.Exchange(ref busy, 0); }
                });
            }
            catch { Interlocked.Exchange(ref busy, 0); }
        }

        // 구간마다 최근에 잰 값들의 중앙값. 잰 적이 없으면 빈 배열.
        public RouteHop[] Usual()
        {
            lock (gate)
            {
                if (calm.Count == 0) return new RouteHop[0];
                RouteHop[] latest = calm[calm.Count - 1];
                var merged = new RouteHop[latest.Length];
                for (int i = 0; i < merged.Length; i++)
                {
                    var rtts = new List<double>();
                    RouteHop seen = latest[i];
                    foreach (RouteHop[] r in calm)
                    {
                        if (i >= r.Length || r[i].Address == null) continue;
                        rtts.Add(r[i].Rtt);
                        if (seen.Address == null) seen = r[i];
                    }
                    rtts.Sort();
                    merged[i] = new RouteHop
                    {
                        Ttl = i + 1,
                        Address = seen.Address,
                        Reached = latest[i].Reached,
                        Rtt = rtts.Count > 0 ? rtts[rtts.Count / 2] : double.NaN,
                    };
                }
                return merged;
            }
        }

        // 지연이 시작된 구간의 번호. 그새 가라앉았거나 알 수 없으면 0.
        // 중간 장비 하나만 느린 것은 그 장비가 자기 앞 핑을 늦게 처리한 것이라서, 그 뒤로 목적지까지 계속 느릴 때만 시작점으로 본다.
        public static int DelayStart(RouteHop[] usual, RouteHop[] now, double minRise)
        {
            if (usual.Length == 0 || now.Length == 0) return 0;
            RouteHop end = now[now.Length - 1], endUsual = usual[usual.Length - 1];
            if (!end.Reached || !endUsual.Reached) return 0;
            double rise = end.Rtt - endUsual.Rtt;
            if (rise < minRise) return 0;
            int start = end.Ttl;
            for (int i = Math.Min(now.Length, usual.Length) - 1; i >= 0; i--)
            {
                if (now[i].Address == null || double.IsNaN(usual[i].Rtt) || now[i].Reached) continue;
                if (now[i].Rtt - usual[i].Rtt < 0.5 * rise) break;
                start = now[i].Ttl;
            }
            return start;
        }

        // 튄 순간의 경로에서 알아낸 것을 한 문장으로. 말할 것이 없으면 null.
        public static string Describe(RouteHop[] usual, RouteHop[] now, double minRise)
        {
            if (now.Length == 0 || usual.Length == 0) return null;
            RouteHop end = now[now.Length - 1];
            if (!end.Reached)
            {
                // 평소에는 그 뒤로도 응답하던 구간이 있을 때만 '여기서 끊겼다'고 할 수 있다.
                bool further = usual.Any(h => h.Ttl > end.Ttl && h.Address != null);
                return further ? end.Ttl + "번째 구간(" + end.Address + ")까지만 응답하고 그 뒤로 끊겼어요" : null;
            }
            int start = DelayStart(usual, now, minRise);
            if (start == 0) return null;
            RouteHop at = now[start - 1];
            double before = start <= usual.Length ? usual[start - 1].Rtt : double.NaN;
            string text = start + "번째 구간(" + at.Address + ")부터 늘었어요" +
                (double.IsNaN(before) ? "" : " (" + Fmt.Ms(before) + "→" + Fmt.Ms(at.Rtt) + ")");
            // 평소값을 아는 구간만 '평소대로'라고 할 수 있다.
            double rise = end.Rtt - usual[usual.Length - 1].Rtt;
            RouteHop fine = now.Take(start - 1).LastOrDefault(h => h.Ttl <= usual.Length && h.Rtt - usual[h.Ttl - 1].Rtt < 0.5 * rise);
            return fine == null ? text : text + " · " + fine.Ttl + "번째 구간(" + fine.Address + ")까지는 평소대로";
        }
    }
}
