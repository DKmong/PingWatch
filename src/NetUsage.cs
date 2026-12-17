using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace PingWatch
{
    // 프로그램별 인터넷 사용량. 작업 관리자/리소스 모니터와 같은 출처인 커널 네트워크 이벤트(ETW)를 받아
    // 프로세스별로 보낸/받은 바이트를 누적한다.
    // 프로세스 I/O 카운터에는 네트워크가 안 잡히고, ETW 세션은 관리자 권한이 있어야 만들 수 있어서
    // 관리자로 실행됐을 때만 동작한다.
    // 64비트 프로세스 전용: ETW 구조체를 64비트 오프셋으로 직접 읽고 쓴다 (32비트 윈도우에서는 끈다).
    sealed class NetUsage : IDisposable
    {
        // ETW 세션 이름은 PC 전체에서 하나라서, 빠른 사용자 전환으로 두 사용자가 함께 켜면
        // 서로의 세션을 "남은 세션"으로 보고 꺼 버린다. 윈도우 세션 번호를 붙여 사용자마다 따로 쓴다.
        // 같은 윈도우 세션에서 비정상 종료로 남은 것은 이름이 같으므로 Start()가 그대로 정리한다.
        // 가장 긴 이름도 24자라 PropsNameSpace(1024바이트) 안에 넉넉히 들어간다.
        static readonly string SessionName = "PingWatch-Net-" + CurrentSessionId();
        // 세션 번호를 붙이기 전의 이름. 예전 빌드가 비정상 종료하며 남긴 세션은 재부팅 전까지 계속 돌아서 한 번 치운다
        // (다른 사용자가 예전 빌드를 켜 둔 중이면 그쪽 측정이 꺼지는데, 예전 빌드끼리도 그랬다).
        const string LegacySessionName = "PingWatch-Net";
        static int legacyCleared;
        static readonly Guid KernelNetwork = new Guid("7dd42a49-5329-4832-8dfd-43d979153a88");   // Microsoft-Windows-Kernel-Network
        const ulong KeywordIPv4 = 0x10, KeywordIPv6 = 0x20;

        // EVENT_TRACE_PROPERTIES (x64): 고정부 120바이트 뒤에 세션 이름이 붙는다.
        const int PropsFixed = 120, PropsNameSpace = 1024;
        // EVENT_TRACE_LOGFILEW (x64) 448바이트
        const int LogFileSize = 448, LogFileLoggerName = 8, LogFileMode = 28, LogFileCallback = 424;
        // EVENT_RECORD (x64)
        const int RecProvider = 24, RecEventId = 40, RecUserDataLength = 86, RecUserData = 96;

        const uint RealTimeMode = 0x100;               // EVENT_TRACE_REAL_TIME_MODE / PROCESS_TRACE_MODE_REAL_TIME
        const uint EventRecordMode = 0x10000000;       // PROCESS_TRACE_MODE_EVENT_RECORD
        const uint ControlStop = 1;
        const int ErrorAlreadyExists = 183;
        const int IdleDropMs = 10 * 60 * 1000;         // 이만큼 인터넷을 안 쓴 프로세스는 누적에서 뺀다 (끝난 프로세스가 쌓이지 않게)

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        delegate void EventRecordCallback(IntPtr record);

        [DllImport("advapi32.dll", EntryPoint = "StartTraceW", CharSet = CharSet.Unicode)]
        static extern int StartTrace(out ulong handle, string name, IntPtr properties);

        [DllImport("advapi32.dll", EntryPoint = "ControlTraceW", CharSet = CharSet.Unicode)]
        static extern int ControlTrace(ulong handle, string name, IntPtr properties, uint code);

        [DllImport("advapi32.dll")]
        static extern int EnableTraceEx2(ulong handle, ref Guid provider, uint controlCode, byte level,
            ulong matchAny, ulong matchAll, uint timeout, IntPtr enableParameters);

        [DllImport("advapi32.dll", EntryPoint = "OpenTraceW", SetLastError = true)]
        static extern ulong OpenTrace(IntPtr logfile);

        [DllImport("advapi32.dll")]
        static extern int ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);

        [DllImport("advapi32.dll")]
        static extern int CloseTrace(ulong handle);

        readonly object gate = new object();
        readonly Dictionary<int, long[]> totals = new Dictionary<int, long[]>();   // pid -> [보낸, 받은 누적 바이트, 마지막으로 쓴 시각(TickCount)]
        readonly List<int> idle = new List<int>();   // Snapshot에서 뺄 pid를 모으는 자리 (gate 아래)
        readonly EventRecordCallback callback;   // 네이티브 쪽이 들고 있으므로 수집되지 않게 필드로 잡아 둔다
        readonly long providerLo, providerHi;
        ulong session;
        ulong trace = ulong.MaxValue;
        IntPtr logfile, loggerName;
        Thread pump;

        NetUsage()
        {
            callback = OnEvent;
            byte[] g = KernelNetwork.ToByteArray();
            providerLo = BitConverter.ToInt64(g, 0);
            providerHi = BitConverter.ToInt64(g, 8);
        }

        // 실패하면 null과 사용자에게 보여 줄 이유를 돌려준다.
        public static NetUsage TryStart(bool isAdmin, out string error)
        {
            error = null;
            if (IntPtr.Size != 8)
            {
                error = "32비트 윈도우에서는 지원하지 않아요";
                return null;
            }
            if (!isAdmin)
            {
                error = "관리자 권한으로 실행해야 보여요";
                return null;
            }
            var n = new NetUsage();
            int rc = n.Start();
            if (rc == 0) return n;
            n.Dispose();
            error = rc == 5 ? "관리자 권한으로 실행해야 보여요" : "측정을 시작하지 못했어요 (오류 코드 " + rc + ")";
            return null;
        }

        int Start()
        {
            if (Interlocked.Exchange(ref legacyCleared, 1) == 0) StopByName(LegacySessionName);
            IntPtr props = NewProperties();
            try
            {
                int rc = StartTrace(out session, SessionName, props);
                if (rc == ErrorAlreadyExists)
                {
                    // 지난번에 비정상 종료해서 남은 세션. 정리하고 다시 만든다.
                    StopSession(0);
                    Marshal.FreeHGlobal(props);
                    props = NewProperties();
                    rc = StartTrace(out session, SessionName, props);
                }
                if (rc != 0)
                {
                    session = 0;
                    return rc;
                }
            }
            finally { Marshal.FreeHGlobal(props); }

            Guid provider = KernelNetwork;
            int en = EnableTraceEx2(session, ref provider, 1 /* ENABLE_PROVIDER */, 5 /* VERBOSE */, KeywordIPv4 | KeywordIPv6, 0, 0, IntPtr.Zero);
            if (en != 0) return en;

            logfile = Zeroed(LogFileSize);
            loggerName = Marshal.StringToHGlobalUni(SessionName);
            Marshal.WriteIntPtr(logfile, LogFileLoggerName, loggerName);
            Marshal.WriteInt32(logfile, LogFileMode, unchecked((int)(RealTimeMode | EventRecordMode)));
            Marshal.WriteIntPtr(logfile, LogFileCallback, Marshal.GetFunctionPointerForDelegate(callback));
            trace = OpenTrace(logfile);
            if (trace == ulong.MaxValue) return Marshal.GetLastWin32Error();

            ulong[] handles = { trace };
            pump = new Thread(() =>
            {
                ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
                // Dispose가 기다리다 포기해도 이벤트가 오는 동안에는 이 객체와 콜백이 수집되지 않게 붙잡아 둔다.
                GC.KeepAlive(this);
            });
            pump.IsBackground = true;
            pump.Name = "PingWatch ETW";
            pump.Start();
            return 0;
        }

        // 못 읽으면 0. 형식 초기화 중에 불리므로 예외를 밖으로 내보내지 않는다.
        static int CurrentSessionId()
        {
            try
            {
                using (System.Diagnostics.Process p = System.Diagnostics.Process.GetCurrentProcess())
                {
                    return p.SessionId;
                }
            }
            catch { return 0; }
        }

        static IntPtr NewProperties()
        {
            int size = PropsFixed + PropsNameSpace * 2;
            IntPtr p = Zeroed(size);
            Marshal.WriteInt32(p, 0, size);              // Wnode.BufferSize
            Marshal.WriteInt32(p, 40, 1);                // Wnode.ClientContext: QPC 시계
            Marshal.WriteInt32(p, 44, 0x00020000);       // Wnode.Flags: WNODE_FLAG_TRACED_GUID
            Marshal.WriteInt32(p, 48, 64);               // BufferSize (KB)
            Marshal.WriteInt32(p, 64, (int)RealTimeMode);   // LogFileMode
            Marshal.WriteInt32(p, 68, 1);                // FlushTimer: 1초마다 넘겨받아 지연 없이 집계
            Marshal.WriteInt32(p, 112, PropsFixed + PropsNameSpace);   // LogFileNameOffset
            Marshal.WriteInt32(p, 116, PropsFixed);      // LoggerNameOffset
            return p;
        }

        static IntPtr Zeroed(int size)
        {
            IntPtr p = Marshal.AllocHGlobal(size);
            Marshal.Copy(new byte[size], 0, p, size);
            return p;
        }

        // 이름으로 세션을 멈춘다. 그런 세션이 없으면 아무 일도 없다.
        static void StopByName(string name)
        {
            IntPtr props = NewProperties();
            try { ControlTrace(0, name, props, ControlStop); }
            catch { }
            finally { Marshal.FreeHGlobal(props); }
        }

        void StopSession(ulong handle)
        {
            IntPtr props = NewProperties();
            try { ControlTrace(handle, handle == 0 ? SessionName : null, props, ControlStop); }
            finally { Marshal.FreeHGlobal(props); }
        }

        // ProcessTrace 스레드에서 이벤트마다 불린다. 전송/수신 이벤트만 골라 [PID, 바이트]를 더한다.
        void OnEvent(IntPtr rec)
        {
            try
            {
                if (Marshal.ReadInt64(rec, RecProvider) != providerLo || Marshal.ReadInt64(rec, RecProvider + 8) != providerHi) return;
                int dir;
                switch ((ushort)Marshal.ReadInt16(rec, RecEventId))
                {
                    case 10: case 26: case 42: case 58: dir = 0; break;   // TCP/UDP, IPv4/IPv6 보냄
                    case 11: case 27: case 43: case 59: dir = 1; break;   // 받음
                    default: return;
                }
                if ((ushort)Marshal.ReadInt16(rec, RecUserDataLength) < 8) return;
                IntPtr data = Marshal.ReadIntPtr(rec, RecUserData);
                int pid = Marshal.ReadInt32(data, 0);
                long size = (uint)Marshal.ReadInt32(data, 4);
                lock (gate)
                {
                    long[] t;
                    if (!totals.TryGetValue(pid, out t)) totals[pid] = t = new long[3];
                    t[dir] += size;
                    t[2] = Environment.TickCount;
                }
            }
            catch { }
        }

        // pid -> [보낸, 받은] 누적 바이트의 복사본. 한동안 조용했다가 빠진 프로세스가 다시 쓰면 0부터 다시 센다.
        public Dictionary<int, long[]> Snapshot()
        {
            lock (gate)
            {
                int now = Environment.TickCount;
                idle.Clear();
                foreach (var kv in totals)
                {
                    // TickCount는 49일마다 한 바퀴 돌아서 넘침 검사 없이 뺀다.
                    if (unchecked(now - (int)kv.Value[2]) > IdleDropMs) idle.Add(kv.Key);
                }
                for (int i = 0; i < idle.Count; i++) totals.Remove(idle[i]);
                var copy = new Dictionary<int, long[]>(totals.Count);
                foreach (var kv in totals) copy[kv.Key] = new long[] { kv.Value[0], kv.Value[1] };
                return copy;
            }
        }

        public void Dispose()
        {
            if (session != 0)
            {
                StopSession(session);   // 세션을 멈추면 ProcessTrace가 돌아온다
                session = 0;
            }
            if (trace != ulong.MaxValue)
            {
                CloseTrace(trace);
                trace = ulong.MaxValue;
            }
            if (pump != null && !pump.Join(3000)) return;   // 아직 콜백 중이면 버퍼를 풀지 않는다 (프로세스 종료 때 정리됨)
            if (logfile != IntPtr.Zero) Marshal.FreeHGlobal(logfile);
            if (loggerName != IntPtr.Zero) Marshal.FreeHGlobal(loggerName);
            logfile = IntPtr.Zero;
            loggerName = IntPtr.Zero;
        }
    }
}
