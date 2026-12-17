using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace PingWatch
{
    // 윈도우 설정을 바꾸는 부분. PowerShell이나 netsh 같은 다른 프로그램을 띄우지 않고 WMI와 윈도우 API를 직접 부른다.
    // 보안 프로그램이 '프로그램이 PowerShell을 실행'하는 걸 차단해서(실제로 '액세스가 거부되었습니다'로 막혔다) 이렇게 한다.
    // 클래스/속성 이름은 윈도우에 들어 있는 PowerShell 모듈 정의(NetQos, NetAdapter, DeliveryOptimization)와 같다.
    static class SysConfig
    {
        const string StdCim = @"root\StandardCimv2";
        const string DoNs = @"root\Microsoft\Windows\DeliveryOptimization";
        public const int DoAdminProvider = 9;   // ConfigProvider.AdminProvider (5 레지스트리, 7 MDM, 8 설정 앱, 9 관리자, 99 기본값)
        // WMI 서비스나 랜카드 드라이버가 멈춰 있으면 조회가 끝없이 기다린다. 시간이 넘으면 예외가 나고 부른 쪽이 실패로 처리한다.
        // (쓰기와 메서드 호출은 System.Management가 이 값을 쓰지 않아서 Bounded로 감싸 WriteSeconds 안에 포기한다.)
        static readonly TimeSpan WmiTimeout = TimeSpan.FromSeconds(30);
        const int WriteSeconds = 60;

        // work를 따로 돌리고 seconds 안에 안 끝나면 포기한다 (남은 스레드는 백그라운드라 앱 종료를 막지 않는다).
        static void Bounded(Action work, int seconds)
        {
            Exception failed = null;
            var t = new Thread(delegate ()
            {
                // 이 스레드에서 새어 나간 예외는 앱을 죽인다. 잡아서 부른 쪽에 넘긴다.
                try { work(); }
                catch (Exception ex) { failed = ex; }
            });
            t.IsBackground = true;
            t.Start();
            if (!t.Join(seconds * 1000)) throw new TimeoutException("윈도우 설정 서비스(WMI)가 응답하지 않아요");
            if (failed != null) throw failed;
        }

        static ManagementNamedValueCollection Option(string name, object value)
        {
            var c = new ManagementNamedValueCollection();
            c.Add(name, value);
            return c;
        }

        static string Esc(string s)
        {
            return s.Replace("\\", "\\\\").Replace("'", "\\'");
        }

        // 속성의 실제 CIM 형식에 맞춰 숫자를 넣는다 (형식이 다르면 Put이 실패한다).
        static void SetNumber(ManagementBaseObject o, string prop, ulong v)
        {
            switch (o.Properties[prop].Type)
            {
                case CimType.SInt8: o[prop] = (sbyte)v; break;
                case CimType.UInt8: o[prop] = (byte)v; break;
                case CimType.SInt16: o[prop] = (short)v; break;
                case CimType.UInt16: o[prop] = (ushort)v; break;
                case CimType.UInt32: o[prop] = (uint)v; break;
                case CimType.SInt32: o[prop] = (int)v; break;
                default: o[prop] = v; break;
            }
        }

        static List<ManagementObject> Query(string ns, string wql, ManagementNamedValueCollection ctx)
        {
            var opts = new EnumerationOptions();
            opts.Timeout = WmiTimeout;
            if (ctx != null) opts.Context = ctx;
            var list = new List<ManagementObject>();
            using (var s = new ManagementObjectSearcher(new ManagementScope(ns), new ObjectQuery(wql), opts))
            using (ManagementObjectCollection res = s.Get())
            {
                foreach (ManagementObject o in res) list.Add(o);
            }
            return list;
        }

        static void CheckReturn(ManagementBaseObject outParams, string what)
        {
            if (outParams == null) return;
            foreach (PropertyData p in outParams.Properties)
            {
                if (p.Name != "ReturnValue" || p.Value == null) continue;
                long rv = Convert.ToInt64(p.Value);
                if (rv != 0) throw new InvalidOperationException(what + " 실패 (코드 " + rv + ")");
            }
        }

        // ---------- QoS 정책 (New-/Get-/Remove-NetQosPolicy와 같은 클래스) ----------
        // ActiveStore에 만들어서 재부팅하면 저절로 사라진다.

        // 정책 여러 개를 연달아 만들 때 연결과 클래스 조회를 한 번만 하려고 따로 연다. 다 쓰면 Dispose 한다.
        public static ManagementClass OpenQosClass()
        {
            var sync = new object();
            ManagementClass result = null;
            bool gaveUp = false;
            try
            {
                Bounded(delegate
                {
                    var scope = new ManagementScope(StdCim);
                    scope.Connect();
                    var cls = new ManagementClass(scope, new ManagementPath("MSFT_NetQosPolicySettingData"), null);
                    try { cls.Get(); }
                    catch
                    {
                        cls.Dispose();
                        throw;
                    }
                    // 기다리다 포기한 뒤에 연결이 끝났으면 받을 쪽이 없으니 여기서 닫는다.
                    lock (sync)
                    {
                        if (gaveUp) cls.Dispose();
                        else result = cls;
                    }
                }, WriteSeconds);
            }
            catch
            {
                lock (sync)
                {
                    gaveUp = true;
                    if (result != null) result.Dispose();
                    result = null;
                }
                throw;
            }
            lock (sync) return result;
        }

        public static void AddUploadLimit(ManagementClass cls, string policyName, string exeName, ulong bitsPerSecond)
        {
            AddPolicy(cls, policyName, exeName, "ThrottleRateAction", bitsPerSecond);
        }

        // 그 프로그램이 보내는 패킷에 우선 표시(DSCP)를 붙인다. 속도는 건드리지 않는다.
        public static void AddPriorityMark(ManagementClass cls, string policyName, string exeName, int dscp)
        {
            AddPolicy(cls, policyName, exeName, "DSCPAction", (ulong)dscp);
        }

        static void AddPolicy(ManagementClass cls, string policyName, string exeName, string action, ulong value)
        {
            Bounded(delegate
            {
                using (ManagementObject p = cls.CreateInstance())
                {
                    p["Name"] = policyName;
                    p["AppPathNameMatchCondition"] = exeName;
                    SetNumber(p, action, value);
                    SetNumber(p, "NetworkProfile", 7);   // 도메인|공용|개인 = 모든 네트워크
                    var put = new PutOptions();
                    put.Context = Option("PolicyStore", "ActiveStore");
                    put.Type = PutType.CreateOnly;
                    p.Put(put);
                }
            }, WriteSeconds);
        }

        // 이름이 그 접두사로 시작하는 정책(업로드 제한, 우선 표시)을 모두 지운다.
        public static int RemoveQosPolicies(string namePrefix)
        {
            int n = 0;
            Bounded(delegate
            {
                foreach (ManagementObject o in Query(StdCim, "SELECT * FROM MSFT_NetQosPolicySettingData", Option("PolicyStore", "ActiveStore")))
                {
                    using (o)
                    {
                        string name = o["Name"] as string;
                        if (name == null || !name.StartsWith(namePrefix, StringComparison.Ordinal)) continue;
                        var del = new DeleteOptions();
                        del.Context = Option("PolicyStore", "ActiveStore");
                        o.Delete(del);
                        n++;
                    }
                }
            }, WriteSeconds);
            return n;
        }

        // ---------- 전송 최적화 (윈도우 업데이트 다운로드) ----------

        // "퍼센트 제공자코드" (예: "45 99"). 되돌릴 때 쓴다.
        public static string GetDoBackgroundLimit()
        {
            foreach (ManagementObject o in Query(DoNs, "SELECT DownBackLimitPct, DownBackLimitPctProvider FROM MSFT_DeliveryOptimizationConfig", null))
            {
                using (o) return Convert.ToInt32(o["DownBackLimitPct"]) + " " + Convert.ToInt32(o["DownBackLimitPctProvider"]);
            }
            throw new InvalidOperationException("전송 최적화 설정을 읽지 못했어요");
        }

        // pct가 null이면 관리자 값을 지워 원래(설정 앱이나 기본값)대로 돌린다 (Set-DOPercentageMaxBackgroundBandwidth -Reset).
        public static void SetDoBackgroundLimit(int? pct)
        {
            Bounded(delegate
            {
                using (var cls = new ManagementClass(new ManagementScope(DoNs), new ManagementPath("MSFT_DeliveryOptimizationConfig"), null))
                {
                    ManagementBaseObject inp = cls.GetMethodParameters("SetDownloadRateLimitPct");
                    inp["background"] = true;
                    if (pct != null) SetNumber(inp, "limitPct", (ulong)pct.Value);
                    CheckReturn(cls.InvokeMethod("SetDownloadRateLimitPct", inp, null), "업데이트 다운로드 제한");
                }
            }, WriteSeconds);
        }

        // 1 = LAN만 (같은 집 PC끼리만 나눔, 인터넷의 다른 PC로 업로드 안 함)
        public static void SetDoDownloadMode(int mode)
        {
            Bounded(delegate
            {
                using (var cls = new ManagementClass(new ManagementScope(DoNs), new ManagementPath("MSFT_DeliveryOptimizationConfig"), null))
                {
                    ManagementBaseObject inp = cls.GetMethodParameters("SetDownloadMode");
                    SetNumber(inp, "downloadMode", (ulong)mode);
                    CheckReturn(cls.InvokeMethod("SetDownloadMode", inp, null), "전송 최적화 모드 변경");
                }
            }, WriteSeconds);
        }

        // ---------- 랜카드 ----------

        public static void SetAdvancedProperty(string adapter, string keyword, string value)
        {
            Bounded(delegate
            {
                var found = Query(StdCim, "SELECT * FROM MSFT_NetAdapterAdvancedPropertySettingData WHERE Name='" + Esc(adapter) +
                                          "' AND RegistryKeyword='" + Esc(keyword) + "'", null);
                if (found.Count == 0) throw new InvalidOperationException(keyword + " 항목이 없어요");
                foreach (ManagementObject o in found)
                {
                    using (o)
                    {
                        o["RegistryValue"] = new[] { value };
                        var put = new PutOptions();
                        put.Context = Option("NoRestart", true);   // 끝에 한 번만 재시작
                        put.Type = PutType.UpdateOnly;
                        o.Put(put);
                    }
                }
            }, WriteSeconds);
        }

        // '전원을 절약하기 위해 컴퓨터가 이 장치를 끌 수 있음' 해제 (1 = Disabled)
        public static void DisallowTurnOff(string adapter)
        {
            Bounded(delegate
            {
                var found = Query(StdCim, "SELECT * FROM MSFT_NetAdapterPowerManagementSettingData WHERE Name='" + Esc(adapter) + "'", null);
                if (found.Count == 0) throw new InvalidOperationException("전원 관리 설정을 찾지 못했어요");
                foreach (ManagementObject o in found)
                {
                    using (o)
                    {
                        SetNumber(o, "AllowComputerToTurnOffDevice", 1);
                        var put = new PutOptions();
                        put.Context = Option("NoRestart", true);
                        put.Type = PutType.UpdateOnly;
                        o.Put(put);
                    }
                }
            }, WriteSeconds);
        }

        public static void RestartAdapter(string adapter)
        {
            Bounded(delegate
            {
                var found = Query(StdCim, "SELECT * FROM MSFT_NetAdapter WHERE Name='" + Esc(adapter) + "'", null);
                if (found.Count == 0) throw new InvalidOperationException("랜카드를 찾지 못했어요");
                foreach (ManagementObject o in found)
                {
                    using (o) CheckReturn(o.InvokeMethod("Restart", null, null), "랜카드 재시작");
                }
            }, WriteSeconds);
        }

        // ---------- 전원 계획 (powrprof). 관리자 권한 없이도 바꿀 수 있다. ----------

        static readonly Guid HighPerformance = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
        static readonly Guid UltimatePerformance = new Guid("e9a42b02-d5df-448d-aa00-03f14749eb61");
        static readonly Guid Balanced = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        static readonly Guid PowerSaver = new Guid("a1841308-3541-4fab-bc81-f71556f20b4a");

        // 윈도우 기본 '균형 조정'이나 '절전'인지. 게임 모드는 이때만 전원 계획을 바꾼다.
        public static bool IsStockSaving(Guid g)
        {
            return g == Balanced || g == PowerSaver;
        }

        // '고성능'이나 '최고의 성능'인지
        public static bool IsHighPerformance(Guid g)
        {
            return g == HighPerformance || g == UltimatePerformance;
        }

        [DllImport("powrprof.dll")]
        static extern uint PowerGetActiveScheme(IntPtr rootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        static extern uint PowerSetActiveScheme(IntPtr rootPowerKey, ref Guid schemeGuid);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr mem);

        public static Guid GetPowerScheme()
        {
            IntPtr p;
            uint rc = PowerGetActiveScheme(IntPtr.Zero, out p);
            if (rc != 0) throw new InvalidOperationException("전원 계획을 읽지 못했어요 (코드 " + rc + ")");
            try { return (Guid)Marshal.PtrToStructure(p, typeof(Guid)); }
            finally { LocalFree(p); }
        }

        public static void SetPowerScheme(Guid g)
        {
            uint rc = PowerSetActiveScheme(IntPtr.Zero, ref g);
            if (rc != 0) throw new InvalidOperationException("전원 계획을 바꾸지 못했어요 (코드 " + rc + ")");
        }

        // '고성능'이 없는 PC(요즘 노트북에 흔함)는 '최고의 성능'을 시도하고, 그것도 없으면 실패를 알린다.
        public static void SetHighPerformance()
        {
            Guid g = HighPerformance;
            if (PowerSetActiveScheme(IntPtr.Zero, ref g) == 0) return;
            g = UltimatePerformance;
            if (PowerSetActiveScheme(IntPtr.Zero, ref g) == 0) return;
            throw new InvalidOperationException("이 PC에는 고성능 전원 계획이 없어요");
        }

        // ---------- Xbox 게임 바 백그라운드 녹화 ('지난 몇 분 녹화'). 사용자별 설정이라 관리자 권한이 필요 없다. ----------
        // 값이 없으면 꺼진 것(기본값)이다.
        const string GameDvrKey = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";

        public static bool BackgroundRecordingOn()
        {
            using (Microsoft.Win32.RegistryKey k = Native.OpenUserKey(GameDvrKey, false))
            {
                object v = k == null ? null : k.GetValue("HistoricalCaptureEnabled");
                return v is int && (int)v != 0;
            }
        }

        public static void DisableBackgroundRecording()
        {
            using (Microsoft.Win32.RegistryKey k = Native.CreateUserKey(GameDvrKey))
            {
                k.SetValue("HistoricalCaptureEnabled", 0, Microsoft.Win32.RegistryValueKind.DWord);
            }
        }

        // ---------- 마우스 가속 ('포인터 정확도 높이기'). 사용자별 설정이라 관리자 권한이 필요 없다. ----------
        const uint SpiGetMouse = 0x0003, SpiSetMouse = 0x0004, SpifUpdateIniFile = 0x01, SpifSendChange = 0x02;

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        static extern bool SystemParametersInfo(uint action, uint param, int[] value, uint winIni);

        // [0], [1]은 가속이 붙는 기준, [2]가 가속 켜짐(0이 아니면 켜짐)
        public static bool MouseAccelOn()
        {
            var a = new int[3];
            if (!SystemParametersInfo(SpiGetMouse, 0, a, 0)) throw new InvalidOperationException("마우스 설정을 읽지 못했어요");
            return a[2] != 0;
        }

        // 제어판에서 체크를 풀 때와 같은 값(0, 0, 0)으로 저장하고 다른 프로그램에 알린다.
        // 다른 관리자 계정으로 켜져 있으면 윈도우가 이 값을 그 관리자 프로필에 저장하므로, 지금 값만 바꾸고
        // 세션에 로그온한 계정의 프로필에는 제어판이 쓰는 값을 직접 적는다 (다음 로그온에도 남도록).
        public static void DisableMouseAccel()
        {
            if (Native.SessionUserSid() == null)
            {
                if (!SystemParametersInfo(SpiSetMouse, 0, new int[3], SpifUpdateIniFile | SpifSendChange))
                    throw new InvalidOperationException("마우스 설정을 바꾸지 못했어요");
                return;
            }
            if (!SystemParametersInfo(SpiSetMouse, 0, new int[3], SpifSendChange))
                throw new InvalidOperationException("마우스 설정을 바꾸지 못했어요");
            using (Microsoft.Win32.RegistryKey k = Native.CreateUserKey(@"Control Panel\Mouse"))
            {
                if (k == null) throw new InvalidOperationException("마우스 설정을 저장하지 못했어요");
                k.SetValue("MouseSpeed", "0", Microsoft.Win32.RegistryValueKind.String);
                k.SetValue("MouseThreshold1", "0", Microsoft.Win32.RegistryValueKind.String);
                k.SetValue("MouseThreshold2", "0", Microsoft.Win32.RegistryValueKind.String);
            }
        }

        // ---------- 윈도우 게임 모드. 사용자별 설정. 값이 없으면 켜진 것(윈도우 10 1903 이후 기본값)이다. ----------
        const string GameBarKey = @"Software\Microsoft\GameBar";

        public static bool WindowsGameModeOff()
        {
            using (Microsoft.Win32.RegistryKey k = Native.OpenUserKey(GameBarKey, false))
            {
                object v = k == null ? null : k.GetValue("AutoGameModeEnabled");
                return v is int && (int)v == 0;
            }
        }

        public static void EnableWindowsGameMode()
        {
            using (Microsoft.Win32.RegistryKey k = Native.CreateUserKey(GameBarKey))
            {
                k.SetValue("AutoGameModeEnabled", 1, Microsoft.Win32.RegistryValueKind.DWord);
            }
        }

        public static string Short(Exception ex)
        {
            return ex.Message.Trim().Replace("\r", " ").Replace("\n", " ");
        }
    }

    // 게임 모드: 사용자가 켜 둔 동안만 윈도우 설정을 잠시 바꾸고, 끄면 되돌린다. 게임을 알아보고 스스로 켜지지는 않는다.
    //   업로드 제한(항상 + 자동), 윈도우 업데이트 다운로드 5%, 전원 고성능, 무거운 백그라운드 프로그램 우선순위 낮춤.
    //   와이파이면 등록한 게임(Settings.Games)이 보내는 패킷에 우선 표시(DSCP)를 붙인다. 무선 구간에서 먼저 나가게 하는 것이라
    //   유선에서는 효과가 없어 붙이지 않는다.
    // 등록한 게임은 어떤 제한에도 넣지 않고, 게임 프로세스의 우선순위는 절대 건드리지 않는다: 안티치트(뱅가드, EAC 등)가 막거나 수상하게 볼 수 있다.
    // 우선 표시는 윈도우의 QoS 정책에 실행 파일 이름을 적는 것이라 게임 프로세스를 열지 않는다.
    // 업로드 제한과 우선 표시(QoS)는 ActiveStore라 재부팅하면 사라지고, 낮춘 우선순위는 그 프로그램을 다시 켜면 원래대로다.
    // 나머지(업데이트 제한, 전원)는 바꾸기 전에 상태 파일을 남겨서 앱이 비정상 종료돼도 다음 실행 때 되돌린다.
    sealed class GameMode
    {
        public enum Phase { Off, NeedAdmin, Busy, On, Failed }

        const string PolicyPrefix = "PingWatch-";
        const int DoLimitPct = 5;
        // EF(46): 실시간 통신에 쓰는 표준 표시. 와이파이(WMM)는 이 값을 보고 일반 데이터보다 먼저 보낸다.
        const int GameDscp = 46;
        static string StateFile { get { return Path.Combine(Settings.DataDir, "PingWatch.gamemode"); } }

        readonly object gate = new object();
        Phase phase = Phase.Off;
        bool applied, busy, manual;
        string summary = "";
        string problems = "";
        string note;       // 튐 기록에 붙일 한 줄 (켜져 있을 때만)

        // 켜진 동안의 결과 (gate 아래). 자동으로 뭔가 늘어날 때마다 요약을 다시 만든다.
        int staticOk, markOk, limitMbps;
        bool doOk, powerOk;
        string powerSkip;  // 전원 계획을 바꾸지 않은 이유 (이미 고성능, 직접 고른 계획)
        readonly List<string> fails = new List<string>();
        readonly List<string> autoLimited = new List<string>();
        readonly HashSet<string> autoFailed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // 실패한 건 다시 시도하지 않음
        readonly Dictionary<int, Lowered> lowered = new Dictionary<int, Lowered>();                   // pid -> 원래 우선순위
        string frontExe;   // 마지막 확인 때 맨 앞에 있던 프로그램 (UI 스레드만)
        readonly HashSet<int> demoteFailed = new HashSet<int>();
        string autoNote = "";
        const string NeedNetNote = "자동 제한은 프로그램별 인터넷 측정이 켜져 있어야 해요";
        int epoch;         // 켜질 때마다 1씩: 자동 감지의 이전 기록을 버리는 신호
        string[] memState; // 마지막으로 적은 상태 파일 내용. 파일 쓰기·읽기가 실패해도 이번 실행 안에서는 되돌리게 (Apply/Revert만, busy로 겹치지 않음)

        sealed class Lowered
        {
            public string Exe;
            public ProcessPriorityClass Original;
            public DateTime At;   // 낮춘 시각. 그 뒤에 이 프로그램이 띄운 프로세스는 낮은 우선순위를 물려받는다.
            public HashSet<int> Known;   // 낮출 때 이미 있던 pid들 (같이 낮춘 기록끼리 함께 쓴다). 여기 없으면 그 뒤에 생긴 프로세스다.
        }

        // ---------- 자동 감지 (5초마다) ----------
        const double AutoLimitKBs = 300;   // 업로드가 초당 이 이상이고
        const int AutoHits = 2;            // 연속 이만큼 확인되면 제한 (한 번 튄 것으로는 안 건다)
        const double AutoEverySec = 5;
        const double HeavyCpuPct = 15;     // 전체 CPU의 이만큼 이상을 계속 쓰는 백그라운드 프로그램은 우선순위를 낮춘다
        // 업로드 자동 제한에서 뺄 윈도우 자체. svchost는 여러 윈도우 기능이 한 프로세스에 묶여 있어서 통째로 막으면 안 된다.
        static readonly HashSet<string> NeverAuto = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "svchost.exe", "System.exe", "Idle.exe", "Registry.exe", "smss.exe", "csrss.exe", "wininit.exe",
            "services.exe", "lsass.exe", "MsMpEng.exe",
        };
        // 우선순위를 낮추면 안 되는 것: 윈도우 자체, 화면·소리·입력 담당(낮추면 오히려 끊긴다),
        // 안티치트(건드리면 의심받을 수 있다), 보안 프로그램, 이 앱, 그리고 게임 런처.
        // 런처를 낮추면 거기서 실행한 게임이 '보통 이하'를 물려받아 게임 우선순위를 건드린 것과 같아진다.
        static readonly Regex NeverDemote = new Regex(
            @"^(System|Idle|Registry|smss|csrss|wininit|winlogon|services|lsass|svchost|dwm|audiodg|explorer|ctfmon|sihost|fontdrvhost|" +
            @"TextInputHost|ShellExperienceHost|StartMenuExperienceHost|SearchHost|SearchApp|MsMpEng|NisSrv|SecurityHealth\w*|" +
            @"vgc|vgtray|EasyAntiCheat\w*|EAAntiCheat\w*|BEService\w*|BattlEye\w*|FACEIT\w*|PnkBstr\w*|Riot\w*|League\w*|GameMon\w*|BlackCipher\w*|" +
            @"x3|xhunter\w*|nProtect\w*|AhnLab\w*|V3\w*|ALYac\w*|AYAgent\w*|PingWatch|" +
            @"steam|steamwebhelper|steamservice|Battle\.net|Agent|EpicGamesLauncher|EpicWebHelper|EpicOnlineServices\w*|EADesktop|EABackgroundService|" +
            @"EALocalHostSvc|Origin\w*|upc|UbisoftConnect|Uplay\w*|GalaxyClient\w*|GOG\w*|NGM\w*|Nexon\w*|STOVE\w*|KakaoGame\w*|.*Launcher.*)$",
            RegexOptions.IgnoreCase);
        readonly int selfPid = Process.GetCurrentProcess().Id;
        readonly Stopwatch autoClock = Stopwatch.StartNew();
        // 아래는 UI 스레드(Tick)에서만 쓴다.
        readonly Dictionary<string, int> hot = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, int> cpuHot = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Dictionary<int, long> lastSent;
        Dictionary<int, ProcSample> lastProcs;
        double lastSentAt, lastProcsAt, lastCheckAt = double.MinValue;
        int seenEpoch = -1;
        string[] runningGames = new string[0];
        readonly Dictionary<int, string> procNames = new Dictionary<int, string>();                       // pid -> 이름 (틱마다 다시 채움)
        readonly HashSet<string> procNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 상태 파일이 남아 있는지. 화면이 매초 물어보므로 디스크를 보지 않고 파일을 건드린 직후에만 다시 확인한다.
        volatile bool stateOnDisk;

        public GameMode()
        {
            stateOnDisk = StateFileExists();
        }

        static bool StateFileExists()
        {
            try { return File.Exists(StateFile); }
            catch { return false; }
        }

        public Phase State { get { lock (gate) return phase; } }
        // 사용자가 켜 두었는지 (관리자가 아니어서 아직 적용하지 못한 때도 true).
        public bool Manual { get { lock (gate) return manual; } }
        public string Summary { get { lock (gate) return summary; } }
        public string Problems { get { lock (gate) return problems; } }
        public string Note { get { lock (gate) return phase == Phase.On ? note : null; } }
        // 지금 켜져 있는 등록 게임들. 버벅임 기록이 쓴다.
        public string[] RunningGames { get { return runningGames; } }

        // 윈도우 자체, 안티치트, 보안 프로그램, 게임 런처처럼 게임 본체가 아닌 것으로 정해 둔 이름인지 (확장자 없이).
        public static bool IsSystemOrLauncher(string name)
        {
            return NeverDemote.IsMatch(name);
        }

        // 지난번에 바꾼 설정이 아직 안 되돌려졌는지. 관리자가 아니면 시작할 때 다 되돌리지 못해서 남아 있을 수 있다.
        public bool PendingRestore
        {
            get
            {
                lock (gate) if (applied || busy) return false;
                return stateOnDisk;
            }
        }

        // 켜고 끄는 것은 사용자뿐이다 (최적화 화면의 단추, 트레이 메뉴). 실제로 바꾸는 일은 다음 Tick이 한다.
        public void SetManual(bool on)
        {
            lock (gate) manual = on;
        }

        // UI 타이머에서 2초마다. 무거운 일은 스레드 풀에서 한다.
        // wireless: 지금 와이파이로 연결돼 있는지 (켤 때만 물어본다)
        // netTotals: 프로그램별 [보낸, 받은] 누적 바이트 (관리자 측정이 꺼져 있으면 null)
        public void Tick(Settings cfg, bool isAdmin, Func<bool> wireless, Func<Dictionary<int, long[]>> netTotals)
        {
            // 프로세스 목록은 틱마다 한 번만 훑고, 게임 확인과 자동 감지가 같이 쓴다.
            // 목록을 못 받았으면 이번 틱은 건너뛴다 (게임이 꺼진 것으로 보면 안 된다).
            if (!Native.ProcessNames(procNames)) return;
            procNameSet.Clear();
            foreach (string n in procNames.Values) procNameSet.Add(n);
            runningGames = Running(cfg.Games);
            Settings snap = null;
            lock (gate)
            {
                if (busy) return;
                if (applied && !manual)
                {
                    // 사용자가 껐다. 되돌린다.
                    busy = true;
                    phase = Phase.Busy;
                    ThreadPool.QueueUserWorkItem(delegate { SafeRevert(); });
                    return;
                }
                if (!manual)
                {
                    phase = Phase.Off;
                    return;
                }
                if (!applied)
                {
                    if (!isAdmin)
                    {
                        phase = Phase.NeedAdmin;
                        return;
                    }
                    busy = true;
                    phase = Phase.Busy;
                    snap = cfg.Clone();
                }
                else if (phase != Phase.On) return;
            }
            if (snap != null)
            {
                // 엔진의 잠금을 잡으므로 gate 밖에서 묻는다. busy를 올려 두었으니 그 사이 다른 틱이 끼어들지 않는다.
                bool wifi = wireless();
                ThreadPool.QueueUserWorkItem(delegate { SafeApply(snap, wifi); });
                return;
            }
            AutoCheck(cfg, netTotals, procNames);
        }

        string[] Running(IEnumerable<string> games)
        {
            var list = new List<string>();
            foreach (string g in games)
            {
                if (procNameSet.Contains(Path.GetFileNameWithoutExtension(g))) list.Add(g);
            }
            return list.ToArray();
        }

        void AutoCheck(Settings cfg, Func<Dictionary<int, long[]>> netTotals, Dictionary<int, string> names)
        {
            double now = autoClock.Elapsed.TotalSeconds;
            if (now - lastCheckAt < AutoEverySec) return;
            lastCheckAt = now;
            int ep;
            List<string> already;
            HashSet<int> skipPids;
            lock (gate)
            {
                ep = epoch;
                already = autoLimited.Concat(autoFailed).ToList();
                skipPids = new HashSet<int>(lowered.Keys.Concat(demoteFailed));
            }
            if (ep != seenEpoch)
            {
                // 새로 켜졌다: 지난번 기록으로 계산하지 않는다.
                seenEpoch = ep;
                hot.Clear();
                cpuHot.Clear();
                lastSent = null;
                lastProcs = null;
            }

            List<string> addUpload = cfg.AutoLimit ? FindHeavyUploaders(cfg, netTotals, now, already, names) : new List<string>();
            List<KeyValuePair<int, string>> demote = FindToDemote(cfg, now, skipPids);
            RestoreFront(ep);
            if (addUpload.Count == 0 && demote.Count == 0) return;

            lock (gate)
            {
                if (busy || phase != Phase.On || epoch != ep) return;
                busy = true;
            }
            ulong bps = (ulong)cfg.LimitMbps * 1000000UL;
            ThreadPool.QueueUserWorkItem(delegate
            {
                var ok = new List<string>();
                var bad = new List<string>();
                string err = null;
                var low = new Dictionary<int, Lowered>();
                var lowFail = new List<int>();
                // 스레드 풀 예외는 앱을 죽이므로 전체를 감싼다. 아래 lock은 어떤 경우에도 busy를 풀어야 한다.
                try
                {
                    if (addUpload.Count > 0)
                    {
                        ManagementClass cls = null;
                        try
                        {
                            cls = SysConfig.OpenQosClass();
                        }
                        catch (Exception ex)
                        {
                            foreach (string exe in addUpload)
                            {
                                bad.Add(exe);
                                err = "자동 제한 실패(" + exe + "): " + SysConfig.Short(ex);
                            }
                        }
                        if (cls != null)
                        {
                            try
                            {
                                foreach (string exe in addUpload)
                                {
                                    try
                                    {
                                        SysConfig.AddUploadLimit(cls, PolicyPrefix + "auto-" + exe, exe, bps);
                                        ok.Add(exe);
                                    }
                                    catch (Exception ex)
                                    {
                                        bad.Add(exe);
                                        err = "자동 제한 실패(" + exe + "): " + SysConfig.Short(ex);
                                        if (ex is TimeoutException) break;   // 응답이 없으면 남은 것마다 또 기다리지 않는다
                                    }
                                }
                            }
                            finally { cls.Dispose(); }
                        }
                    }
                    if (demote.Count > 0)
                    {
                        // pid 재사용 확인용 이름은 한 번만 훑는다 (UI 스레드의 목록은 여기서 쓰지 않는다).
                        var now2 = new Dictionary<int, string>();
                        // 목록을 못 받았으면 실패로 적지 않고 다음 확인 때 다시 해 본다.
                        if (Native.ProcessNames(now2))
                        {
                            var known = new HashSet<int>(now2.Keys);
                            foreach (var kv in demote)
                            {
                                Lowered l = Demote(kv.Key, kv.Value, now2);
                                if (l != null)
                                {
                                    l.Known = known;
                                    low[kv.Key] = l;
                                }
                                else lowFail.Add(kv.Key);   // 권한이 없는 프로그램 등. 다시 시도하지 않는다.
                            }
                        }
                    }
                }
                catch { }
                lock (gate)
                {
                    busy = false;
                    autoLimited.AddRange(ok);
                    foreach (string b in bad) autoFailed.Add(b);
                    foreach (var kv in low) lowered[kv.Key] = kv.Value;
                    foreach (int p in lowFail) demoteFailed.Add(p);
                    if (err != null) autoNote = err;
                    RefreshSummary();
                }
            });
        }

        // 낮춰 둔 프로그램을 사용자가 맨 앞으로 가져왔으면 원래 우선순위로 돌려준다
        // (등록하지 않은 게임을 뒤에 띄워 둔 채 게임 모드를 켜면 게임이 먼저 낮춰질 수 있다). UI 스레드에서.
        void RestoreFront(int ep)
        {
            string exe = frontExe;
            if (exe == null) return;
            List<KeyValuePair<int, Lowered>> undo;
            lock (gate)
            {
                // 적용·되돌리기가 도는 중이면 다음 확인 때 한다.
                if (busy || phase != Phase.On || epoch != ep || lowered.Count == 0) return;
                undo = lowered.Where(kv => string.Equals(kv.Value.Exe, exe, StringComparison.OrdinalIgnoreCase)).ToList();
                if (undo.Count == 0) return;
                foreach (var kv in undo) lowered.Remove(kv.Key);
                RefreshSummary();
            }
            RestorePriorities(undo);
        }

        // 이번 5초 동안 초당 300KB 넘게 올린 프로그램 (같은 이름의 여러 프로세스는 합친다). 연속으로 넘어야 고른다.
        List<string> FindHeavyUploaders(Settings cfg, Func<Dictionary<int, long[]>> netTotals, double now, List<string> already, Dictionary<int, string> names)
        {
            var add = new List<string>();
            Dictionary<int, long[]> totals = netTotals();
            if (totals == null)
            {
                lock (gate)
                {
                    autoNote = NeedNetNote;
                    RefreshSummary();
                }
                return add;
            }
            if (autoNote == NeedNetNote)
            {
                // 감시를 막 (다시) 시작해서 잠깐 못 쟀던 것. 이제 재고 있으니 안내를 지운다.
                lock (gate)
                {
                    autoNote = "";
                    RefreshSummary();
                }
            }
            var rates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (lastSent != null)
            {
                double sec = Math.Max(0.5, now - lastSentAt);
                foreach (var kv in totals)
                {
                    long prev;
                    if (kv.Key == selfPid || !lastSent.TryGetValue(kv.Key, out prev)) continue;
                    double kbs = (kv.Value[0] - prev) / 1024.0 / sec;
                    if (kbs < 20) continue;   // 거의 안 쓰는 건 이름을 찾을 필요도 없다
                    string name;
                    if (!names.TryGetValue(kv.Key, out name) || name == null) continue;   // 그 사이 끝난 프로그램
                    string exe = name + ".exe";
                    double sum;
                    rates.TryGetValue(exe, out sum);
                    rates[exe] = sum + kbs;
                }
            }
            lastSent = totals.ToDictionary(kv => kv.Key, kv => kv.Value[0]);
            lastSentAt = now;

            // 등록한 게임, 제외 목록, 이미 걸었거나 걸다 실패한 것은 건너뛴다.
            var skip = new HashSet<string>(cfg.Games.Concat(cfg.NeverLimit).Concat(cfg.LimitApps).Concat(already), StringComparer.OrdinalIgnoreCase);
            foreach (string n in hot.Keys.ToList())
            {
                double r;
                if (!rates.TryGetValue(n, out r) || r < AutoLimitKBs) hot.Remove(n);   // 연속으로 넘어야 한다
            }
            foreach (var kv in rates)
            {
                if (kv.Value < AutoLimitKBs || skip.Contains(kv.Key) || NeverAuto.Contains(kv.Key)) continue;
                int h;
                hot.TryGetValue(kv.Key, out h);
                hot[kv.Key] = ++h;
                if (h >= AutoHits) add.Add(kv.Key);
            }
            foreach (string n in add) hot.Remove(n);
            return add;
        }

        // 우선순위를 낮출 프로세스. '항상 제한할 프로그램'(OneDrive, 토렌트 등)은 켜져 있으면 바로, 그 밖에는 CPU를 계속 많이 쓰는 것.
        // 등록한 게임, 제외 목록, 윈도우·안티치트·보안 프로그램·게임 런처는 빼고.
        List<KeyValuePair<int, string>> FindToDemote(Settings cfg, double now, HashSet<int> skipPids)
        {
            var result = new List<KeyValuePair<int, string>>();
            Dictionary<int, ProcSample> snap = Native.SnapshotProcesses();
            var games = new HashSet<string>(cfg.Games, StringComparer.OrdinalIgnoreCase);
            var never = new HashSet<string>(cfg.NeverLimit, StringComparer.OrdinalIgnoreCase);
            var always = new HashSet<string>(cfg.LimitApps, StringComparer.OrdinalIgnoreCase);
            // 게임 실행 파일 이름의 앞부분이 같은 프로세스(예: VALORANT-Win64-Shipping 옆의 VALORANT 런처)도 게임 쪽으로 보고 건드리지 않는다.
            List<string> prefixes = cfg.Games.Select(GamePrefix).Where(p => p.Length >= 4).ToList();
            // 지금 맨 앞에 있는 프로그램은 등록하지 않은 게임일 수 있다. 같은 이름의 프로세스 전부를 건드리지 않는다.
            string front = null;
            ProcSample frontProc;
            int frontPid = Native.ForegroundProcess();
            if (frontPid > 0 && snap.TryGetValue(frontPid, out frontProc) && frontProc != null && frontProc.Name != null) front = frontProc.Name + ".exe";
            frontExe = front;
            Func<string, bool> allowed = exe => !games.Contains(exe) && !never.Contains(exe) && !NeverDemote.IsMatch(Path.GetFileNameWithoutExtension(exe)) &&
                                                !string.Equals(exe, front, StringComparison.OrdinalIgnoreCase) &&
                                                !prefixes.Any(p => exe.StartsWith(p, StringComparison.OrdinalIgnoreCase));

            var cpuByExe = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var pidsByExe = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            double sec = Math.Max(0.5, now - lastProcsAt);
            int cores = Environment.ProcessorCount;
            foreach (var kv in snap)
            {
                if (kv.Key == selfPid || kv.Key <= 4) continue;
                string exe = kv.Value.Name + ".exe";
                List<int> pids;
                if (!pidsByExe.TryGetValue(exe, out pids)) pidsByExe[exe] = pids = new List<int>();
                pids.Add(kv.Key);
                ProcSample b;
                if (lastProcs == null || kv.Value.Cpu < 0 || !lastProcs.TryGetValue(kv.Key, out b) || b.Cpu < 0) continue;
                double sum;
                cpuByExe.TryGetValue(exe, out sum);
                cpuByExe[exe] = sum + (kv.Value.Cpu - b.Cpu) / (sec * 1e7 * cores) * 100;
            }
            lastProcs = snap;
            lastProcsAt = now;

            foreach (string n in cpuHot.Keys.ToList())
            {
                double c;
                if (!cpuByExe.TryGetValue(n, out c) || c < HeavyCpuPct) cpuHot.Remove(n);
            }
            var pick = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string exe in pidsByExe.Keys)
                if (always.Contains(exe) && allowed(exe)) pick.Add(exe);
            foreach (var kv in cpuByExe)
            {
                if (kv.Value < HeavyCpuPct || !allowed(kv.Key)) continue;
                int h;
                cpuHot.TryGetValue(kv.Key, out h);
                cpuHot[kv.Key] = ++h;
                if (h >= AutoHits)
                {
                    pick.Add(kv.Key);
                    cpuHot.Remove(kv.Key);
                }
            }
            foreach (string exe in pick)
                foreach (int pid in pidsByExe[exe])
                    if (!skipPids.Contains(pid)) result.Add(new KeyValuePair<int, string>(pid, exe));
            return result;
        }

        // 한 단계만 낮춘다(보통 이하). '실시간'은 물론 '낮음'까지 내리지 않는다. 이미 낮으면 손대지 않는다.
        static Lowered Demote(int pid, string exe, Dictionary<int, string> names)
        {
            try
            {
                if (!SameExe(names, pid, exe)) return null;   // 그 사이 끝났거나 pid가 재사용됨
                using (Process p = Process.GetProcessById(pid))
                {
                    ProcessPriorityClass orig = p.PriorityClass;
                    if (orig == ProcessPriorityClass.BelowNormal || orig == ProcessPriorityClass.Idle) return null;
                    p.PriorityClass = ProcessPriorityClass.BelowNormal;
                    var l = new Lowered();
                    l.Exe = exe;
                    l.Original = orig;
                    l.At = DateTime.Now;
                    return l;
                }
            }
            catch { return null; }
        }

        // "VALORANT-Win64-Shipping.exe" -> "VALORANT", "League of Legends.exe" -> "League"
        static string GamePrefix(string exe)
        {
            string n = Path.GetFileNameWithoutExtension(exe);
            int i = n.IndexOfAny(new[] { '-', ' ', '_', '.' });
            return i > 0 ? n.Substring(0, i) : n;
        }

        // 그 pid가 지금도 같은 프로그램인지 (없으면 false).
        static bool SameExe(Dictionary<int, string> names, int pid, string exe)
        {
            string name;
            return names.TryGetValue(pid, out name) && name != null && string.Equals(name + ".exe", exe, StringComparison.OrdinalIgnoreCase);
        }

        // gate 아래에서 부른다.
        void RefreshSummary()
        {
            var did = new List<string>();
            if (staticOk > 0) did.Add("업로드 제한 " + staticOk + "개(" + limitMbps + "Mbps)");
            if (autoLimited.Count > 0) did.Add("자동 제한: " + string.Join(", ", autoLimited.Select(n => Path.GetFileNameWithoutExtension(n))));
            if (lowered.Count > 0)
            {
                var names = lowered.Values.Select(l => Path.GetFileNameWithoutExtension(l.Exe)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                did.Add("우선순위 낮춤: " + string.Join(", ", names.Take(3)) + (names.Count > 3 ? " 외 " + (names.Count - 3) + "개" : ""));
            }
            if (markOk > 0) did.Add("게임 통신 우선 표시 " + markOk + "개");
            if (doOk) did.Add("업데이트 " + DoLimitPct + "% 제한");
            if (powerOk) did.Add("전원 고성능");
            else if (powerSkip != null) did.Add(powerSkip);
            summary = did.Count > 0 ? string.Join(" · ", did) : "아무 설정도 바꾸지 못했어요";
            problems = string.Join(" / ", fails.Concat(autoNote.Length > 0 ? new[] { autoNote } : new string[0]));
            note = "켜짐 · " + summary;
        }

        // wireless: 켜는 순간 와이파이로 연결돼 있었는지. 우선 표시는 이때만 붙인다.
        void Apply(Settings cfg, bool wireless)
        {
            var errs = new List<string>();
            // 지난번에 다 못 되돌린 기록이 남아 있으면 그때 적어 둔 '원래 값'을 지킨다 (지금 값은 우리가 바꾼 값일 수 있다).
            bool unreadable;
            string[] left = ReadState(out unreadable) ?? memState;
            // 기록이 있는데 읽을 수 없으면 덮어쓸 때 원래 값을 잃는다. 이번에는 기록이 필요한 설정(업데이트·전원)을 건드리지 않는다.
            bool canRecord = !(unreadable && left == null);
            if (!canRecord) errs.Add("지난번 기록 파일을 읽지 못해서 업데이트·전원 설정은 건드리지 않았어요");
            string doPrev = left != null ? left[0] : "unknown";
            string powerPrev = left != null ? left[1] : "";
            // 바꾸기 전에 먼저 기록: 도중에 꺼져도 다음 실행 때 되돌릴 수 있게.
            // 파일에 적지 못하면 앱이 꺼진 뒤까지 남는 설정(업데이트·전원)은 바꾸지 않는다.
            if (canRecord && !WriteState(doPrev, powerPrev))
            {
                canRecord = false;
                errs.Add("상태 파일을 쓸 수 없어 업데이트·전원 설정은 건드리지 않았어요");
            }

            try { SysConfig.RemoveQosPolicies(PolicyPrefix); }
            catch { }   // 남은 게 없으면 그만

            // 항상 제한할 프로그램. 등록한 게임은 어느 경우에도 제한하지 않는다.
            var protect = new HashSet<string>(cfg.Games, StringComparer.OrdinalIgnoreCase);
            List<string> limit = cfg.LimitApps.Where(a => !protect.Contains(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // 와이파이일 때만 등록한 게임에 우선 표시를 붙인다.
            string[] mark = cfg.GamePriority && wireless ? cfg.Games : new string[0];
            int qosOk = 0, marked = 0;
            if (limit.Count > 0 || mark.Length > 0)
            {
                ManagementClass cls = null;
                try { cls = SysConfig.OpenQosClass(); }
                catch (Exception ex) { errs.Add((limit.Count > 0 ? "업로드 제한" : "우선 표시") + " 실패: " + SysConfig.Short(ex)); }
                if (cls != null)
                {
                    try
                    {
                        bool timedOut = false;
                        foreach (string a in limit)
                        {
                            try
                            {
                                SysConfig.AddUploadLimit(cls, PolicyPrefix + a, a, (ulong)cfg.LimitMbps * 1000000UL);
                                qosOk++;
                            }
                            catch (Exception ex)
                            {
                                if (!errs.Any(e => e.StartsWith("업로드", StringComparison.Ordinal))) errs.Add("업로드 제한 실패: " + SysConfig.Short(ex));
                                if (ex is TimeoutException)
                                {
                                    timedOut = true;   // 응답이 없으면 남은 것마다 또 기다리지 않는다 (우선 표시도)
                                    break;
                                }
                            }
                        }
                        if (!timedOut)
                        {
                            foreach (string gameExe in mark)
                            {
                                try
                                {
                                    SysConfig.AddPriorityMark(cls, PolicyPrefix + "prio-" + gameExe, gameExe, GameDscp);
                                    marked++;
                                }
                                catch (Exception ex)
                                {
                                    if (!errs.Any(e => e.StartsWith("우선 표시", StringComparison.Ordinal))) errs.Add("우선 표시 실패: " + SysConfig.Short(ex));
                                    if (ex is TimeoutException) break;
                                }
                            }
                        }
                    }
                    finally { cls.Dispose(); }
                }
            }

            bool doDone = false;
            if (canRecord)
            {
                try
                {
                    bool recorded = true;
                    if (doPrev == "unknown")
                    {
                        string cur = SysConfig.GetDoBackgroundLimit();
                        if (WriteState(cur, powerPrev)) doPrev = cur;
                        else
                        {
                            recorded = false;
                            memState = new[] { doPrev, powerPrev };   // 바꾸지 않았으니 되돌릴 것도 없다
                            errs.Add("상태 파일을 쓸 수 없어 업데이트 제한을 건너뛰었어요");
                        }
                    }
                    if (recorded)
                    {
                        SysConfig.SetDoBackgroundLimit(DoLimitPct);
                        doDone = true;
                    }
                }
                catch (Exception ex) { errs.Add("업데이트 제한 실패: " + SysConfig.Short(ex)); }
            }

            bool powerDone = false;
            string skip = null;
            if (cfg.PowerBoost && canRecord)
            {
                try
                {
                    Guid cur = SysConfig.GetPowerScheme();
                    // 바꾸는 건 윈도우 기본 '균형 조정'·'절전'일 때만. 이미 고성능·최고의 성능이면 그대로 두고,
                    // 직접 만들었거나 제조사가 넣은 계획은 사용자의 선택이라 건드리지 않는다.
                    // (지난번 기록이 남아 있으면 지금 계획은 우리가 바꿔 둔 것이므로 기록의 원래 값을 지키며 다시 켠다.)
                    if (powerPrev.Length == 0 && !SysConfig.IsStockSaving(cur))
                        skip = SysConfig.IsHighPerformance(cur) ? "전원은 이미 고성능" : "전원 계획은 직접 고른 그대로";
                    else
                    {
                        bool recorded = true;
                        if (powerPrev.Length == 0)
                        {
                            if (WriteState(doPrev, cur.ToString())) powerPrev = cur.ToString();
                            else
                            {
                                recorded = false;
                                memState = new[] { doPrev, powerPrev };   // 바꾸지 않았으니 되돌릴 것도 없다
                                errs.Add("상태 파일을 쓸 수 없어 전원 계획은 그대로 뒀어요");
                            }
                        }
                        if (recorded)
                        {
                            SysConfig.SetHighPerformance();
                            powerDone = true;
                        }
                    }
                }
                catch (Exception ex) { errs.Add("전원 고성능 실패: " + SysConfig.Short(ex)); }
            }

            lock (gate)
            {
                applied = true;
                busy = false;
                epoch++;
                staticOk = qosOk;
                markOk = marked;
                limitMbps = cfg.LimitMbps;
                doOk = doDone;
                powerOk = powerDone;
                powerSkip = skip;
                fails.Clear();
                fails.AddRange(errs);
                autoLimited.Clear();
                autoFailed.Clear();
                lowered.Clear();
                demoteFailed.Clear();
                autoNote = "";
                RefreshSummary();
                // 하나도 못 바꿨으면 '켜짐'이라고 하지 않는다 (예: 보안 프로그램이 막은 경우). 끄면 남은 기록만 정리한다.
                phase = qosOk > 0 || marked > 0 || doDone || powerDone ? Phase.On : Phase.Failed;
            }
        }

        // 스레드 풀 예외는 앱을 죽인다. 예상 못 한 예외가 나도 busy는 풀어야 한다.
        // 일부만 바뀌었을 수 있으니 켜진 것으로 두어, 끌 때 되돌리게 한다.
        void SafeApply(Settings cfg, bool wireless)
        {
            try { Apply(cfg, wireless); }
            catch
            {
                lock (gate)
                {
                    applied = true;
                    busy = false;
                    phase = Phase.Failed;
                }
            }
        }

        // 되돌리다 예상 못 한 예외가 나면 곧바로 다시 시도하지 않는다. 상태 파일이 남아 있으면 다음 실행 때 되돌린다.
        void SafeRevert()
        {
            try { Revert(); }
            catch
            {
                lock (gate)
                {
                    applied = false;
                    busy = false;
                    phase = Phase.Off;
                }
            }
        }

        // 스레드 풀에서. 종료할 때는 Shutdown이 직접 부른다.
        void Revert()
        {
            bool unreadable;
            string[] st = ReadState(out unreadable) ?? memState;
            var errs = new List<string>();
            List<KeyValuePair<int, Lowered>> restore;
            lock (gate)
            {
                restore = lowered.ToList();
                lowered.Clear();
            }
            RestorePriorities(restore);
            try { SysConfig.RemoveQosPolicies(PolicyPrefix); }
            catch (Exception ex) { errs.Add("업로드 제한 해제: " + SysConfig.Short(ex)); }
            // 되돌리지 못한 것만 기록에 남긴다. 되돌린 것을 다음 실행 때 또 되돌리면 그 사이 사용자가 바꾼 설정을 덮어쓴다.
            string doLeft = "unknown", powerLeft = "";
            if (st == null && unreadable) errs.Add("기록 파일을 읽지 못했어요");
            if (st != null)
            {
                // "unknown"이면 업데이트 제한을 바꾸기 전에 멈춘 것이라 손대지 않는다.
                if (st[0] != "unknown")
                {
                    // 원래 관리자 값이 있었으면 그 값으로, 아니면 우리가 건 값만 지운다.
                    string[] prev = st[0].Split(' ');
                    int pct, provider;
                    bool hadAdmin = prev.Length == 2 && int.TryParse(prev[0], out pct) && int.TryParse(prev[1], out provider) && provider == SysConfig.DoAdminProvider;
                    try { SysConfig.SetDoBackgroundLimit(hadAdmin ? int.Parse(prev[0]) : (int?)null); }
                    catch (Exception ex)
                    {
                        errs.Add("업데이트 제한 해제: " + SysConfig.Short(ex));
                        doLeft = st[0];
                    }
                }
                if (st[1].Length > 0)
                {
                    try
                    {
                        // 게임 중에 사용자가 직접 다른 계획으로 바꿨으면 그 선택을 그대로 둔다.
                        if (SysConfig.IsHighPerformance(SysConfig.GetPowerScheme())) SysConfig.SetPowerScheme(new Guid(st[1]));
                    }
                    catch (Exception ex)
                    {
                        errs.Add("전원 계획 복구: " + SysConfig.Short(ex));
                        powerLeft = st[1];
                    }
                }
            }
            bool ok = errs.Count == 0;
            if (ok)
            {
                memState = null;
                try { File.Delete(StateFile); }
                catch { }
                stateOnDisk = StateFileExists();
            }
            else if (!unreadable)
            {
                // 업로드 제한만 못 풀었어도 기록을 남겨서 다음 관리자 실행 때 다시 푼다.
                WriteState(doLeft, powerLeft);
            }
            lock (gate)
            {
                // 실패해도 곧바로 다시 시도하지 않는다(2초마다 실패를 되풀이하게 됨). 상태 파일이 남아 있으면 화면에
                // '지난번 설정이 아직 안 되돌려졌어요'가 뜨고, 다음에 관리자로 실행할 때 다시 되돌린다.
                applied = false;
                busy = false;
                phase = Phase.Off;
                summary = ok ? "" : "되돌리기 일부 실패: " + string.Join(" / ", errs.Take(2));
                problems = "";
                note = null;
                autoLimited.Clear();
                autoFailed.Clear();
                demoteFailed.Clear();
                autoNote = "";
            }
        }

        // 낮춘 뒤에 생긴 프로세스인지. 낮출 때 없던 pid이거나 시작 시각이 낮춘 시각보다 늦으면 그렇다
        // (시계가 뒤로 돌려져도 앞쪽 조건이 잡는다).
        static bool BornAfter(Process p, Lowered l)
        {
            if (l.Known != null && !l.Known.Contains(p.Id)) return true;
            return p.StartTime > l.At;
        }

        // 낮춘 프로세스를 원래 우선순위로. 낮춘 뒤에 그 프로그램이 띄운 프로세스(크롬 탭, 거기서 실행한 다른 프로그램 등)는
        // '보통 이하'를 물려받았으므로 '보통'으로 돌린다.
        static void RestorePriorities(List<KeyValuePair<int, Lowered>> restore)
        {
            var done = new HashSet<int>();
            var roots = new Dictionary<int, Lowered>();   // 지금도 기록한 그 프로그램인 pid
            var names = new Dictionary<int, string>();
            // 목록을 못 받았으면 pid마다 직접 이름을 확인한다 (되돌리기를 건너뛰면 안 된다).
            bool listed = restore.Count > 0 && Native.ProcessNames(names);
            foreach (var kv in restore)
            {
                try
                {
                    if (!listed)
                    {
                        using (Process p = Process.GetProcessById(kv.Key))
                        {
                            if (string.Equals(p.ProcessName + ".exe", kv.Value.Exe, StringComparison.OrdinalIgnoreCase))
                            {
                                roots[kv.Key] = kv.Value;
                                p.PriorityClass = kv.Value.Original;
                            }
                        }
                    }
                    else if (SameExe(names, kv.Key, kv.Value.Exe))
                    {
                        roots[kv.Key] = kv.Value;
                        using (Process p = Process.GetProcessById(kv.Key)) p.PriorityClass = kv.Value.Original;
                    }
                }
                catch { }   // 이미 꺼진 프로그램은 되돌릴 것도 없다
                done.Add(kv.Key);
            }
            foreach (var g in restore.GroupBy(kv => kv.Value.Exe, StringComparer.OrdinalIgnoreCase))
            {
                Lowered first = g.OrderBy(kv => kv.Value.At).First().Value;
                Process[] same;
                // 프로세스 목록을 못 받으면 이 프로그램은 건너뛴다 (나머지 되돌리기는 계속).
                try { same = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(g.Key)); }
                catch { continue; }
                foreach (Process p in same)
                {
                    try
                    {
                        if (done.Add(p.Id) && BornAfter(p, first) && p.PriorityClass == ProcessPriorityClass.BelowNormal)
                            p.PriorityClass = ProcessPriorityClass.Normal;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }

            // 이름이 다른 프로그램도 낮춘 프로그램이 띄웠으면 '보통 이하'를 물려받는다. 부모를 따라 올라가 낮췄던 프로세스에 닿는 것만 돌린다.
            if (roots.Count == 0) return;
            var parents = new Dictionary<int, int>();
            var created = new Dictionary<int, long>();
            if (!Native.ProcessParents(parents, created)) return;
            foreach (int pid in parents.Keys)
            {
                if (pid <= 4 || done.Contains(pid)) continue;
                try
                {
                    Lowered root = null;
                    int cur = pid;
                    for (int step = 0; step < 8 && root == null; step++)
                    {
                        int par;
                        long curAt, parAt;
                        if (!parents.TryGetValue(cur, out par) || par <= 4) break;
                        // 부모가 자식보다 늦게 만들어졌으면 부모 pid가 재사용된 것이다 (진짜 부모는 이미 끝났다).
                        if (!created.TryGetValue(cur, out curAt) || !created.TryGetValue(par, out parAt) || parAt > curAt) break;
                        if (!roots.TryGetValue(par, out root)) cur = par;
                    }
                    if (root == null) continue;
                    using (Process p = Process.GetProcessById(pid))
                    {
                        if (BornAfter(p, root) && p.PriorityClass == ProcessPriorityClass.BelowNormal)
                            p.PriorityClass = ProcessPriorityClass.Normal;
                    }
                }
                catch { }
            }
        }

        // 지난번에 게임 모드가 켜진 채로 앱이 꺼졌으면 되돌린다. 시작할 때 한 번.
        // 관리자가 아니면 전원 계획만 되돌릴 수 있고, 나머지는 상태 파일로 남아 다음 관리자 실행 때 되돌린다.
        public void Recover()
        {
            if (!File.Exists(StateFile)) return;
            lock (gate)
            {
                if (busy) return;
                busy = true;
                applied = true;
                phase = Phase.Busy;
            }
            ThreadPool.QueueUserWorkItem(delegate { SafeRevert(); });
        }

        // 앱 종료 때. 진행 중인 작업을 기다렸다가 켜져 있으면 되돌린다.
        // 20초 안에 끝나지 않으면(설정 변경이 멈춘 경우) 동시에 되돌리지 않고, 남은 기록으로 다음 실행 때 되돌린다.
        public void Shutdown()
        {
            bool mine = false;
            for (int i = 0; i < 200 && !mine; i++)
            {
                lock (gate)
                {
                    if (!busy)
                    {
                        if (!applied) return;
                        busy = true;
                        mine = true;
                    }
                }
                if (!mine) Thread.Sleep(100);
            }
            if (mine) SafeRevert();
        }

        // 상태 파일: [0] 업데이트 제한 이전 값 "퍼센트 제공자" ("unknown" = 바꾸지 않음), [1] 이전 전원 계획 GUID.
        // 파일 쓰기가 실패해도 이번 실행 안에서는 되돌릴 수 있게 메모리에도 둔다. 파일에 적었으면 true.
        bool WriteState(string doPrev, string powerPrev)
        {
            memState = new[] { doPrev, powerPrev ?? "" };
            bool written = false;
            try
            {
                File.WriteAllLines(StateFile, memState, new UTF8Encoding(false));
                written = true;
            }
            catch { }
            stateOnDisk = StateFileExists();
            return written;
        }

        // 파일이 없으면 null. 있는데 읽지 못하면(보안 프로그램이 잡고 있는 등) null과 unreadable.
        static string[] ReadState(out bool unreadable)
        {
            unreadable = false;
            try
            {
                if (!File.Exists(StateFile)) return null;
                string[] l = File.ReadAllLines(StateFile, Encoding.UTF8);
                return new[] { l.Length > 0 ? l[0] : "unknown", l.Length > 1 ? l[1] : "" };
            }
            catch
            {
                unreadable = true;
                return null;
            }
        }
    }

    // 점검에서 걸린 항목을 버튼 하나로 고친다 (랜카드·전송 최적화는 관리자 권한 필요). 실패한 항목의 이유를 돌려준다 (비어 있으면 성공).
    static class Fixes
    {
        // 랜카드 절전 기능과 '전원을 절약하기 위해 끌 수 있음'을 끈다. 끝에 랜카드를 한 번 재시작해서
        // 몇 초 동안 인터넷이 끊긴다.
        public static List<string> Adapter(string name, List<string> keywords, bool powerMgmt)
        {
            var errs = new List<string>();
            int written = 0;
            foreach (string kw in keywords)
            {
                try
                {
                    SysConfig.SetAdvancedProperty(name, kw, "0");
                    written++;
                }
                catch (Exception ex) { errs.Add(kw + ": " + SysConfig.Short(ex)); }
            }
            if (powerMgmt)
            {
                try
                {
                    SysConfig.DisallowTurnOff(name);
                    written++;
                }
                catch (Exception ex) { errs.Add("전원 관리: " + SysConfig.Short(ex)); }
            }
            // 하나도 못 바꿨으면 재시작해 봐야 인터넷만 끊긴다.
            if (written == 0)
            {
                errs.Add("바꾼 설정이 없어 재시작하지 않았어요");
                return errs;
            }
            try { SysConfig.RestartAdapter(name); }
            catch (Exception ex) { errs.Add("재시작: " + SysConfig.Short(ex)); }
            return errs;
        }

        // 전송 최적화가 인터넷의 다른 PC로 업로드하지 않게 'LAN만'으로.
        public static List<string> DeliveryOptimization()
        {
            var errs = new List<string>();
            try { SysConfig.SetDoDownloadMode(1); }
            catch (Exception ex) { errs.Add(SysConfig.Short(ex)); }
            return errs;
        }

        // Xbox Game Bar의 '백그라운드 녹화'(지난 몇 초를 계속 녹화해 두는 기능)를 끈다. 게임 중 GPU와 디스크를 계속 쓴다.
        // 내 계정 설정이라 관리자 권한이 필요 없다. 직접 누르는 녹화(Win+Alt+R)는 그대로 쓸 수 있다.
        public static List<string> GameBarRecording()
        {
            var errs = new List<string>();
            try { SysConfig.DisableBackgroundRecording(); }
            catch (Exception ex) { errs.Add(SysConfig.Short(ex)); }
            return errs;
        }

        // 마우스 가속 끄기. 윈도우 마우스 설정(포인터 옵션)에서 언제든 다시 켤 수 있다.
        public static List<string> MouseAccel()
        {
            var errs = new List<string>();
            try { SysConfig.DisableMouseAccel(); }
            catch (Exception ex) { errs.Add(SysConfig.Short(ex)); }
            return errs;
        }

        // 윈도우 게임 모드 켜기 (게임 중 업데이트의 드라이버 설치·다시 시작 알림을 막는다).
        public static List<string> WindowsGameMode()
        {
            var errs = new List<string>();
            try { SysConfig.EnableWindowsGameMode(); }
            catch (Exception ex) { errs.Add(SysConfig.Short(ex)); }
            return errs;
        }
    }
}
