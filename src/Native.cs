using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;

namespace PingWatch
{
    sealed class ProcSample
    {
        public string Name;
        public long Cpu = -1;   // 누적 CPU 시간 (100ns). -1 = 권한이 없어 못 읽음
        public long Io = -1;    // 누적 I/O 바이트. 실측해 보니 네트워크는 안 잡히고 사실상 디스크 사용량이다
        public long Mem = -1;   // 실제 메모리 사용량(작업 집합) 바이트
    }

    // 랜카드 하나의 지금 상태와 누적 통계.
    struct LinkStats
    {
        public bool Known;        // 읽었다 (랜카드가 없어졌으면 false)
        public bool Up;           // 랜선이나 와이파이가 연결돼 있다
        public long Sent, Received, Errors;
        public long Mbps;         // 링크 속도 (모르면 0)
    }

    static class Native
    {
        [DllImport("iphlpapi.dll")]
        static extern int GetIfEntry2(IntPtr row);

        [DllImport("iphlpapi.dll")]
        static extern int GetIpNetEntry2(IntPtr row);

        [DllImport("iphlpapi.dll")]
        static extern int SendARP(uint dest, uint source, byte[] mac, ref int length);

        // MIB_IF_ROW2에서 쓰는 자리 (32비트와 64비트가 같다)
        const int IfRowSize = 1352, IfIndex = 8, IfOperStatus = 1156, IfMediaState = 1164, IfSpeed = 1192,
            IfInOctets = 1208, IfInErrors = 1240, IfOutOctets = 1280, IfOutErrors = 1312;

        // 랜카드 상태를 한 번에 읽는다. NetworkInterface는 만들 때의 상태를 그대로 들고 있어서 랜선이 빠진 것을 알려 주지 않는다.
        public static LinkStats Link(int ifIndex)
        {
            var s = new LinkStats();
            IntPtr row = Marshal.AllocHGlobal(IfRowSize);
            try
            {
                Marshal.Copy(new byte[IfRowSize], 0, row, IfRowSize);
                Marshal.WriteInt32(row, IfIndex, ifIndex);
                if (GetIfEntry2(row) != 0) return s;
                s.Known = true;
                s.Up = Marshal.ReadInt32(row, IfOperStatus) == 1 /*IfOperStatusUp*/ && Marshal.ReadInt32(row, IfMediaState) != 2 /*MediaConnectStateDisconnected*/;
                s.Sent = Marshal.ReadInt64(row, IfOutOctets);
                s.Received = Marshal.ReadInt64(row, IfInOctets);
                s.Errors = Marshal.ReadInt64(row, IfInErrors) + Marshal.ReadInt64(row, IfOutErrors);
                ulong bps = (ulong)Marshal.ReadInt64(row, IfSpeed);
                s.Mbps = bps == ulong.MaxValue ? 0 : (long)(bps / 1000000);
                return s;
            }
            catch { return s; }
            finally { Marshal.FreeHGlobal(row); }
        }

        // MIB_IPNET_ROW2에서 쓰는 자리 (32비트와 64비트가 같다)
        const int NetRowSize = 88, NetAddress = 4, NetIfIndex = 28, NetMac = 40, NetMacLength = 72, NetState = 76;

        // 같은 랜 안에 있는 장비의 MAC 주소. 알아내지 못하면 null. 윈도우가 통신하면서 알아 둔 것을 읽기만 한다.
        // ask: 윈도우도 모르면 물어본다. SendARP는 알던 주소까지 지우고 다시 묻는 동안 나가는 패킷(게임 포함)을 세우므로, 알고 있을 때는 절대 부르지 않는다.
        public static byte[] MacOf(IPAddress ip, int ifIndex, bool ask)
        {
            if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return null;
            var mac = new byte[6];
            int length = mac.Length;
            IntPtr row = Marshal.AllocHGlobal(NetRowSize);
            try
            {
                Marshal.Copy(new byte[NetRowSize], 0, row, NetRowSize);
                Marshal.WriteInt16(row, 0, 2 /*AF_INET*/);
                Marshal.Copy(ip.GetAddressBytes(), 0, new IntPtr(row.ToInt64() + NetAddress), 4);
                Marshal.WriteInt32(row, NetIfIndex, ifIndex);
                if (GetIpNetEntry2(row) == 0 && Marshal.ReadInt32(row, NetState) >= 2 /*0, 1 = 아직 모름*/ && Marshal.ReadInt32(row, NetMacLength) == mac.Length)
                {
                    Marshal.Copy(new IntPtr(row.ToInt64() + NetMac), mac, 0, mac.Length);
                    return mac;
                }
                return ask && SendARP(BitConverter.ToUInt32(ip.GetAddressBytes(), 0), 0, mac, ref length) == 0 && length == mac.Length ? mac : null;
            }
            catch { return null; }
            finally { Marshal.FreeHGlobal(row); }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern uint RegisterWindowMessageW(string name);

        [DllImport("user32.dll")]
        static extern bool ChangeWindowMessageFilter(uint message, uint action);

        // 관리자 권한으로 켜져 있으면 탐색기가 보내는 '작업 표시줄이 새로 생겼다'는 알림을 윈도우가 막는다.
        // 그러면 로그온 직후에 켜졌거나 탐색기가 다시 시작됐을 때 트레이 아이콘이 영영 나타나지 않으므로, 그 알림만 받게 한다.
        public static void AllowTaskbarCreated()
        {
            try { ChangeWindowMessageFilter(RegisterWindowMessageW("TaskbarCreated"), 1 /*MSGFLT_ADD*/); }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll")]
        static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll")]
        static extern bool GetProcessIoCounters(IntPtr h, out IO_COUNTERS counters);

        [DllImport("kernel32.dll")]
        static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll")]
        static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        [DllImport("ntdll.dll")]
        static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);

        [StructLayout(LayoutKind.Sequential)]
        struct ENUM_SERVICE_STATUS_PROCESS
        {
            public IntPtr lpServiceName;
            public IntPtr lpDisplayName;
            public int dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint, dwProcessId, dwServiceFlags;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr OpenSCManagerW(string machine, string database, uint access);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool EnumServicesStatusExW(IntPtr scm, int infoLevel, int serviceType, int serviceState, IntPtr buffer, int size,
            out int needed, out int returned, ref int resume, string group);

        [DllImport("advapi32.dll")]
        static extern bool CloseServiceHandle(IntPtr h);

        [StructLayout(LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll")]
        static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

        [DllImport("iphlpapi.dll")]
        static extern int GetBestInterface(uint destAddr, out uint bestIfIndex);

        [DllImport("user32.dll")]
        static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, StringBuilder name, ref int size);

        delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        [DllImport("shell32.dll")]
        static extern int SHQueryUserNotificationState(out int state);

        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumWindowsProc each, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

        [DllImport("user32.dll")]
        static extern int GetWindowLongW(IntPtr hwnd, int index);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int max);

        [DllImport("dwmapi.dll")]
        static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

        // kernel 시간에 idle이 포함돼 있어 total = kernel + user.
        public static void SystemTimes(out long idle, out long total)
        {
            long kernel, user;
            if (!GetSystemTimes(out idle, out kernel, out user))
            {
                idle = 0;
                total = 0;
                return;
            }
            total = kernel + user;
        }

        // 실제 메모리(RAM) 전체와 남은 양 (바이트). 실패하면 false.
        public static bool MemoryStatus(out long total, out long avail)
        {
            var m = new MEMORYSTATUSEX();
            m.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            if (!GlobalMemoryStatusEx(ref m))
            {
                total = avail = 0;
                return false;
            }
            total = (long)m.ullTotalPhys;
            avail = (long)m.ullAvailPhys;
            return true;
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)]
        static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll")]
        static extern void WTSFreeMemory(IntPtr memory);

        const int WtsCurrentSession = -1, WtsUserName = 5, WtsDomainName = 7;

        static string SessionInfo(int infoClass)
        {
            IntPtr buf = IntPtr.Zero;
            try
            {
                int bytes;
                if (!WTSQuerySessionInformationW(IntPtr.Zero, WtsCurrentSession, infoClass, out buf, out bytes) || buf == IntPtr.Zero) return "";
                return Marshal.PtrToStringUni(buf) ?? "";
            }
            finally
            {
                if (buf != IntPtr.Zero) WTSFreeMemory(buf);
            }
        }

        // 지금 윈도우 세션에 로그온한 계정. 다른 관리자 계정으로 권한을 올려 켜면 프로세스 계정과 다르다. 실패하면 false.
        public static bool SessionUser(out string domain, out string user)
        {
            domain = user = "";
            try
            {
                string u = SessionInfo(WtsUserName);
                if (u.Length == 0) return false;
                string d = SessionInfo(WtsDomainName);
                user = u;
                domain = d;
                return true;
            }
            catch
            {
                domain = user = "";
                return false;
            }
        }

        static readonly object sidLock = new object();
        static bool sidKnown;
        static string sessionSid;

        // 세션에 로그온한 계정이 프로세스 계정과 다르면 그 계정의 SID, 같거나 알아내지 못하면 null. 한 번만 알아본다.
        public static string SessionUserSid()
        {
            lock (sidLock)
            {
                if (sidKnown) return sessionSid;
                string sid = null;
                try
                {
                    string domain, user;
                    // 계정이 같으면(같은 계정의 UAC 승격 포함) 계정 변환을 하지 않는다.
                    if (SessionUser(out domain, out user)
                        && !(string.Equals(user, Environment.UserName, StringComparison.OrdinalIgnoreCase)
                             && string.Equals(domain, Environment.UserDomainName, StringComparison.OrdinalIgnoreCase)))
                    {
                        sid = new System.Security.Principal.NTAccount(domain, user)
                            .Translate(typeof(System.Security.Principal.SecurityIdentifier)).Value;
                        if (string.IsNullOrEmpty(sid)) sid = null;
                    }
                }
                catch { sid = null; }
                sessionSid = sid;
                sidKnown = true;
                return sid;
            }
        }

        // 세션에 로그온한 계정의 HKCU 아래 키. 없으면 null. 받은 쪽이 닫는다.
        public static Microsoft.Win32.RegistryKey OpenUserKey(string subKey, bool writable)
        {
            string sid = SessionUserSid();
            if (sid == null) return Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey, writable);
            return Microsoft.Win32.Registry.Users.OpenSubKey(sid + "\\" + subKey, writable);
        }

        // 세션에 로그온한 계정의 HKCU 아래 키를 쓰기용으로 연다 (없으면 만든다). 받은 쪽이 닫는다.
        public static Microsoft.Win32.RegistryKey CreateUserKey(string subKey)
        {
            string sid = SessionUserSid();
            if (sid == null) return Microsoft.Win32.Registry.CurrentUser.CreateSubKey(subKey);
            return Microsoft.Win32.Registry.Users.CreateSubKey(sid + "\\" + subKey);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields;
            public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplaySettingsW")]
        static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE mode);

        const int EnumCurrentSettings = -1, EnumRegistrySettings = -2, DmInterlaced = 2;

        static DEVMODE NewDevMode()
        {
            var m = new DEVMODE();
            m.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            return m;
        }

        // 모니터의 윈도우 설정 주사율과, 같은 해상도에서 고를 수 있는 가장 높은 주사율. 읽기만 한다. 못 읽으면 false.
        // 게임이 전체 화면으로 잠깐 바꾼 값이 아니라 윈도우에 저장된 값을 본다.
        public static bool RefreshRates(string device, out int current, out int max)
        {
            current = max = 0;
            DEVMODE dm = NewDevMode();
            // 저장된 값이 없거나 '하드웨어 기본값'(0, 1)이면 지금 쓰는 값으로
            if (!EnumDisplaySettings(device, EnumRegistrySettings, ref dm) || dm.dmDisplayFrequency <= 1)
            {
                dm = NewDevMode();
                if (!EnumDisplaySettings(device, EnumCurrentSettings, ref dm)) return false;
            }
            current = dm.dmDisplayFrequency;
            if (current <= 1) return false;   // 0, 1 = '하드웨어 기본값'이라 실제 값을 알 수 없다
            max = current;
            for (int i = 0; i < 5000; i++)
            {
                DEVMODE m = NewDevMode();
                if (!EnumDisplaySettings(device, i, ref m)) break;
                if (m.dmPelsWidth == dm.dmPelsWidth && m.dmPelsHeight == dm.dmPelsHeight && (m.dmDisplayFlags & DmInterlaced) == 0 && m.dmDisplayFrequency > max)
                    max = m.dmDisplayFrequency;
            }
            return true;
        }

        // 인터넷으로 나갈 때 쓰는 인터페이스 번호. 실패하면 -1.
        public static int BestInterface(IPAddress dest)
        {
            uint index;
            uint addr = BitConverter.ToUInt32(dest.GetAddressBytes(), 0);
            return GetBestInterface(addr, out index) == 0 ? (int)index : -1;
        }

        // 프로세스의 실행 파일 전체 경로. 열 수 없거나(안티치트가 지키는 게임 등) 그 사이 끝났으면 null.
        public static string ProcessPath(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            catch { return null; }
            finally { CloseHandle(h); }
        }

        // 지금 맨 앞에 있는 창의 프로세스 (없으면 0).
        public static int ForegroundProcess()
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return 0;
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                return (int)pid;
            }
            catch { return 0; }
        }

        // 프로세스가 지금까지 쓴 CPU 시간 (커널+사용자, 100ns 단위). 열 수 없으면 -1.
        public static long ProcessCpu(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return -1;
            try
            {
                long c, e, k, u;
                return GetProcessTimes(h, out c, out e, out k, out u) ? k + u : -1;
            }
            catch { return -1; }
            finally { CloseHandle(h); }
        }

        // Direct3D 전체 화면(독점)으로 도는 프로그램이 있는지. 윈도우가 알림을 미루려고 스스로 판단해 둔 상태를 묻는다.
        public static bool D3DFullScreen()
        {
            try
            {
                int state;
                return SHQueryUserNotificationState(out state) == 0 && state == 3 /*QUNS_RUNNING_D3D_FULL_SCREEN*/;
            }
            catch { return false; }
        }

        // 전체 화면 프로그램(2), Direct3D 전체 화면(3), 프레젠테이션 모드(4) 중 하나인지. 윈도우가 알림을 미루는 상태들이다.
        public static bool FullScreenBusy()
        {
            try
            {
                int state;
                return SHQueryUserNotificationState(out state) == 0 && state >= 2 && state <= 4;
            }
            catch { return false; }
        }

        // 작업 표시줄에 나올 만한 창(보이고, 제목이 있고, 다른 창에 딸리지 않은 것)을 가진 프로세스들.
        public static HashSet<int> WindowedProcesses()
        {
            var pids = new HashSet<int>();
            var title = new StringBuilder(4);
            EnumWindowsProc each = delegate(IntPtr hwnd, IntPtr unused)
            {
                // 여기서 예외가 나가면 윈도우 쪽 호출을 타고 올라가므로 다 막는다.
                try
                {
                    if (!IsWindowVisible(hwnd) || GetWindow(hwnd, 4 /*GW_OWNER*/) != IntPtr.Zero) return true;
                    if ((GetWindowLongW(hwnd, -20 /*GWL_EXSTYLE*/) & 0x80 /*WS_EX_TOOLWINDOW*/) != 0) return true;
                    // 꺼 둔 것처럼 숨겨진 스토어 앱 창(보이는 창으로 잡히지만 화면에는 없다)은 뺀다.
                    int cloaked;
                    if (DwmGetWindowAttribute(hwnd, 14 /*DWMWA_CLOAKED*/, out cloaked, 4) == 0 && cloaked != 0) return true;
                    // 다른 프로그램의 창 제목은 메시지를 보내지 않고 읽어서, 멈춘 프로그램이 있어도 기다리지 않는다.
                    if (GetWindowTextW(hwnd, title, title.Capacity) <= 0) return true;
                    uint pid;
                    GetWindowThreadProcessId(hwnd, out pid);
                    if (pid != 0) pids.Add((int)pid);
                }
                catch { }
                return true;
            };
            try { EnumWindows(each, IntPtr.Zero); }
            catch { }
            GC.KeepAlive(each);
            return pids;
        }

        // 프로세스 목록을 윈도우에서 한 번에 받아 온다. Process 객체를 수백 개 만들지 않으려고 직접 읽는다.
        // UI 스레드, 감시 스레드, 풀 스레드가 모두 부르므로 버퍼와 임시 목록은 walkLock 안에서만 만진다.
        static readonly object walkLock = new object();
        static IntPtr walkBuf = IntPtr.Zero;
        static int walkBufSize;
        static readonly List<int> walkPids = new List<int>();
        static readonly List<string> walkNames = new List<string>();
        static readonly List<long> walkMems = new List<long>();
        static readonly List<int> walkParents = new List<int>();
        static readonly List<long> walkCreated = new List<long>();

        const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
        const int WalkEntryHeader = 0x100;

        // walkLock을 잡은 채로 부른다. 성공하면 walkPids/walkNames/walkMems/walkParents/walkCreated가 같은 순서로 채워진다.
        // 구조체 위치는 64비트 기준이라 32비트에서는 쓰지 않는다. 값이 하나라도 이상하면 전체를 실패로 본다.
        static bool WalkProcesses()
        {
            walkPids.Clear();
            walkNames.Clear();
            walkMems.Clear();
            walkParents.Clear();
            walkCreated.Clear();
            if (IntPtr.Size != 8) return false;
            try
            {
                if (walkBuf == IntPtr.Zero)
                {
                    walkBufSize = 0;
                    walkBuf = Marshal.AllocHGlobal(256 * 1024);
                    walkBufSize = 256 * 1024;
                }

                int len = 0;
                bool got = false;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    int status = NtQuerySystemInformation(5 /*SystemProcessInformation*/, walkBuf, walkBufSize, out len);
                    if (status == 0)
                    {
                        got = true;
                        break;
                    }
                    if (status != StatusInfoLengthMismatch) return false;
                    if (len <= 0 || len > 256 * 1024 * 1024) return false;
                    int want = len + 65536;
                    Marshal.FreeHGlobal(walkBuf);
                    walkBuf = IntPtr.Zero;
                    walkBufSize = 0;
                    walkBuf = Marshal.AllocHGlobal(want);
                    walkBufSize = want;
                }
                if (!got || len <= 0 || len > walkBufSize) return false;

                long start = walkBuf.ToInt64();
                long end = start + len;
                int offset = 0;
                bool finished = false;
                for (int n = 0; n < 100000; n++)
                {
                    if ((long)offset + WalkEntryHeader > len) return false;
                    int next = Marshal.ReadInt32(walkBuf, offset);
                    int nameLen = Marshal.ReadInt16(walkBuf, offset + 0x38) & 0xFFFF;
                    long namePtr = Marshal.ReadInt64(walkBuf, offset + 0x40);
                    int pid = (int)Marshal.ReadInt64(walkBuf, offset + 0x50);
                    long mem = Marshal.ReadInt64(walkBuf, offset + 0x90);
                    long createdAt = Marshal.ReadInt64(walkBuf, offset + 0x20);
                    int parent = (int)Marshal.ReadInt64(walkBuf, offset + 0x58);

                    if ((nameLen & 1) != 0 || nameLen > 1024) return false;
                    string name = "";
                    if (nameLen > 0)
                    {
                        if (namePtr < start || namePtr > end || namePtr + nameLen > end) return false;
                        name = Marshal.PtrToStringUni(new IntPtr(namePtr), nameLen / 2);
                        if (name == null) name = "";
                        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
                    }
                    if (name.Length == 0) name = pid == 0 ? "Idle" : "System";

                    walkPids.Add(pid);
                    walkNames.Add(name);
                    walkMems.Add(mem);
                    walkParents.Add(parent);
                    walkCreated.Add(createdAt);

                    if (next == 0)
                    {
                        finished = true;
                        break;
                    }
                    if (next < WalkEntryHeader || (long)offset + next >= len) return false;
                    offset += next;
                }
                return finished;
            }
            catch
            {
                return false;
            }
        }

        // into를 비우고 실행 중인 모든 프로세스의 pid -> 이름을 채운다. 이름은 Process.ProcessName과 같은 꼴이다
        // (끝의 ".exe"만 뗀 파일 이름, pid 0은 "Idle"). 프로세스를 열지 않고 예외도 내지 않는다.
        // 두 방법이 모두 실패하면 into를 비우고 false (빈 목록을 '아무것도 안 켜져 있음'으로 읽지 않게).
        public static bool ProcessNames(Dictionary<int, string> into)
        {
            if (into == null) return false;
            try
            {
                into.Clear();
                bool ok;
                lock (walkLock)
                {
                    ok = WalkProcesses();
                    if (ok)
                    {
                        for (int i = 0; i < walkPids.Count; i++) into[walkPids[i]] = walkNames[i];
                    }
                }
                if (ok) return true;

                foreach (Process p in Process.GetProcesses())
                {
                    try { into[p.Id] = p.ProcessName; }
                    catch { }
                    finally { p.Dispose(); }
                }
                return true;
            }
            catch
            {
                try { into.Clear(); }
                catch { }
                return false;
            }
        }

        // 둘을 비우고 pid -> 부모 pid, pid -> 만들어진 시각(FILETIME)을 채운다. 부모 pid는 이미 끝났거나 재사용됐을 수 있어서
        // 쓰는 쪽이 만들어진 시각으로 확인한다. 직접 읽기가 안 되면 둘 다 비우고 false (대신할 방법이 없다).
        public static bool ProcessParents(Dictionary<int, int> parents, Dictionary<int, long> created)
        {
            if (parents == null || created == null) return false;
            try
            {
                parents.Clear();
                created.Clear();
                lock (walkLock)
                {
                    if (WalkProcesses())
                    {
                        for (int i = 0; i < walkPids.Count; i++)
                        {
                            parents[walkPids[i]] = walkParents[i];
                            created[walkPids[i]] = walkCreated[i];
                        }
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                try
                {
                    parents.Clear();
                    created.Clear();
                }
                catch { }
                return false;
            }
        }

        // 실행 중인 서비스를 pid별로 모은다 (WMI보다 훨씬 가볍다). 실패하면 into를 비우고 false.
        public static bool RunningServices(Dictionary<int, List<string>> into)
        {
            if (into == null) return false;
            IntPtr scm = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            bool ok = false;
            try
            {
                into.Clear();
                const int size = 256 * 1024;
                int entry = Marshal.SizeOf(typeof(ENUM_SERVICE_STATUS_PROCESS));
                scm = OpenSCManagerW(null, null, 0x0004 /*SC_MANAGER_ENUMERATE_SERVICE*/);
                if (scm != IntPtr.Zero)
                {
                    buf = Marshal.AllocHGlobal(size);
                    long start = buf.ToInt64();
                    int resume = 0;
                    // 한 번에 다 못 받으면 resume으로 이어 받는다. 횟수 제한은 끝나지 않는 경우를 막으려는 것.
                    for (int round = 0; round < 1000; round++)
                    {
                        int needed, returned;
                        bool done = EnumServicesStatusExW(scm, 0, 0x30 /*SERVICE_WIN32*/, 1 /*SERVICE_ACTIVE*/, buf, size,
                            out needed, out returned, ref resume, null);
                        if (!done && Marshal.GetLastWin32Error() != 234 /*ERROR_MORE_DATA*/) break;
                        if (returned < 0 || (long)returned * entry > size) break;
                        bool bad = false;
                        for (int i = 0; i < returned; i++)
                        {
                            var e = (ENUM_SERVICE_STATUS_PROCESS)Marshal.PtrToStructure(new IntPtr(start + (long)i * entry), typeof(ENUM_SERVICE_STATUS_PROCESS));
                            if (e.dwCurrentState != 4 /*SERVICE_RUNNING*/ || e.dwProcessId == 0) continue;
                            long namePtr = e.lpServiceName.ToInt64();
                            if (namePtr < start || namePtr >= start + size)
                            {
                                bad = true;
                                break;
                            }
                            List<string> list;
                            if (!into.TryGetValue(e.dwProcessId, out list)) into[e.dwProcessId] = list = new List<string>();
                            list.Add(Marshal.PtrToStringUni(e.lpServiceName) ?? "");
                        }
                        if (bad) break;
                        if (done)
                        {
                            ok = true;
                            break;
                        }
                        if (returned == 0) break;   // 더 있다는데 하나도 못 받았으면 버퍼로 해결이 안 된다
                    }
                }
            }
            catch
            {
                ok = false;
            }
            finally
            {
                if (scm != IntPtr.Zero)
                {
                    try { CloseServiceHandle(scm); }
                    catch { }
                }
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            }
            if (!ok)
            {
                try { into.Clear(); }
                catch { }
            }
            return ok;
        }

        // 프로세스별 누적 CPU 시간과 I/O 바이트. 권한이 없어 못 여는 프로세스도 이름은 남긴다
        // (ETW가 알려 주는 PID에 이름을 붙이려고).
        public static Dictionary<int, ProcSample> SnapshotProcesses()
        {
            var map = new Dictionary<int, ProcSample>();
            bool ok;
            lock (walkLock)
            {
                ok = WalkProcesses();
                if (ok)
                {
                    // 메모리는 윈도우가 프로세스 목록과 함께 주는 값이라 프로세스를 따로 열지 않는다.
                    for (int i = 0; i < walkPids.Count; i++)
                    {
                        var s = new ProcSample();
                        s.Name = walkNames[i];
                        s.Mem = walkMems[i];
                        map[walkPids[i]] = s;
                    }
                }
            }
            if (!ok) return SnapshotProcessesManaged();

            foreach (KeyValuePair<int, ProcSample> kv in map)
            {
                try
                {
                    ProcSample s = kv.Value;
                    IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, kv.Key);
                    if (h == IntPtr.Zero) continue;
                    try
                    {
                        long c, e, k, u;
                        IO_COUNTERS io;
                        if (GetProcessTimes(h, out c, out e, out k, out u)) s.Cpu = k + u;
                        if (GetProcessIoCounters(h, out io))
                            s.Io = (long)(io.ReadTransferCount + io.WriteTransferCount + io.OtherTransferCount);
                    }
                    finally { CloseHandle(h); }
                }
                catch { }
            }
            return map;
        }

        // 직접 읽기가 안 될 때(32비트이거나 실패) 쓰는 방식.
        static Dictionary<int, ProcSample> SnapshotProcessesManaged()
        {
            var map = new Dictionary<int, ProcSample>();
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    var s = new ProcSample();
                    s.Name = p.ProcessName;
                    map[p.Id] = s;
                    // 메모리는 윈도우가 프로세스 목록과 함께 주는 값이라 프로세스를 따로 열지 않는다.
                    try { s.Mem = p.WorkingSet64; }
                    catch { }
                    IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, p.Id);
                    if (h == IntPtr.Zero) continue;
                    try
                    {
                        long c, e, k, u;
                        IO_COUNTERS io;
                        if (GetProcessTimes(h, out c, out e, out k, out u)) s.Cpu = k + u;
                        if (GetProcessIoCounters(h, out io))
                            s.Io = (long)(io.ReadTransferCount + io.WriteTransferCount + io.OtherTransferCount);
                    }
                    finally { CloseHandle(h); }
                }
                catch { }
                finally { p.Dispose(); }
            }
            return map;
        }

        // 창이 있는 모니터의 DPI. Windows 10 1607 이전이면 0.
        public static int DpiForWindow(IntPtr hwnd)
        {
            try { return (int)GetDpiForWindow(hwnd); }
            catch (EntryPointNotFoundException) { return 0; }
        }

        // Windows 10 20H1+ 는 20, 그 이전 빌드는 19.
        public static void DarkTitleBar(IntPtr hwnd)
        {
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(hwnd, 20, ref on, 4) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, 4);
            }
            catch { }
        }
    }
}
