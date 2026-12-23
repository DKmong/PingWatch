using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace PingWatch
{
    sealed class NetContext
    {
        public int IfIndex;
        public IPAddress Gateway;
        public NetworkInterface Nic;
        public bool Wireless;
        public string Description;
        public bool Direct;        // 공유기 없이 바로 연결됨: Gateway에는 대신 핑할 주소가 들어 있다
        public bool SelfGateway;   // 그 주소가 이 PC 자신의 주소
        public bool V6;            // IPv6로만 연결됨
        public string Via = "";    // 외부로 나가는 길이 이 랜카드가 아니면 그 어댑터의 이름 (인터넷 전체를 태우는 VPN 등)
    }

    sealed class CheckResult
    {
        public NetContext Net;
        public readonly List<Finding> Findings = new List<Finding>();
        public bool PowerSaving;   // 랜카드 절전 기능이 켜져 있음 (튐 설명에 쓴다)
        public readonly FixInfo Fix = new FixInfo();   // 바로 고치기에 쓸 정보
        public readonly List<Finding> PcFindings = new List<Finding>();   // 게임 전 점검의 PC 설정 (따로 다시 읽을 수 있게 나눔)
    }

    static class Checks
    {
        const string StdCim = @"root\StandardCimv2";
        const string DoNs = @"root\Microsoft\Windows\DeliveryOptimization";

        // 드라이버마다 이름이 달라 레지스트리 키워드와 표시 이름(영문/한글) 둘 다로 찾는다.
        static readonly Regex PowerKeyword = new Regex(
            @"^\*EEE$|AdvancedEEE|GreenEthernet|PowerSavingMode|ExtraPowerSaving|GigaLite|AdaptiveLinkCap|BatteryModeLinkSpeed|SelectiveSuspend|SipsEnabled|ULPMode",
            RegexOptions.IgnoreCase);
        static readonly Regex PowerName = new Regex(
            "Energy|EEE|Green|Power Sav|Idle Power|Ultra Low Power|Gigabit Lite|에너지|절전|그린|녹색", RegexOptions.IgnoreCase);
        static readonly Regex NotPower = new Regex(
            @"^\*IdleRestriction$|ReduceSpeedOnPowerDown|WolShutdownLinkSpeed|DeviceSleepOnDisconnect|WakeOn", RegexOptions.IgnoreCase);

        static readonly string[,] HeavyApps =
        {
            { "OneDrive", "OneDrive" }, { "Dropbox", "Dropbox" }, { "GoogleDriveFS", "Google Drive" }, { "iCloudDrive", "iCloud" },
            { "MEGAsync", "MEGA" }, { "steam", "Steam" }, { "EpicGamesLauncher", "Epic Games" }, { "Battle.net", "Battle.net" },
            { "EADesktop", "EA app" }, { "upc", "Ubisoft Connect" }, { "qbittorrent", "qBittorrent" }, { "uTorrent", "uTorrent" },
            { "BitTorrent", "BitTorrent" },
        };

        // 인터넷으로 나가는 인터페이스와 공유기 주소. WMI 없이 가볍게 찾는다.
        // known: 지금 쓰고 있는 연결. 공유기 없는 연결이 그대로면 첫 구간을 다시 찾지 않는다.
        public static NetContext FindNet(NetContext known = null)
        {
            int best = Native.BestInterface(IPAddress.Parse("8.8.8.8"));
            NetworkInterface[] all;
            try { all = NetworkInterface.GetAllNetworkInterfaces(); }
            catch { return null; }

            NetworkInterface pick = null;
            IPAddress pickGw = null;
            int pickIndex = -1;
            string via = "";
            foreach (NetworkInterface n in all)
            {
                if (n.OperationalStatus != OperationalStatus.Up) continue;
                int index;
                IPAddress gw = null;
                try
                {
                    IPInterfaceProperties p = n.GetIPProperties();
                    IPv4InterfaceProperties v4 = p.GetIPv4Properties();
                    if (v4 == null) continue;
                    index = v4.Index;
                    foreach (GatewayIPAddressInformation g in p.GatewayAddresses)
                    {
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
                        {
                            gw = g.Address;
                            break;
                        }
                    }
                }
                catch { continue; }
                if (gw == null)
                {
                    if (index == best) via = n.Description;
                    continue;
                }
                if (index == best || pick == null)
                {
                    pick = n;
                    pickGw = gw;
                    pickIndex = index;
                    if (index == best) break;
                }
            }
            if (pick == null)
            {
                // IPv4 게이트웨이가 없는 연결 (PC가 직접 건 PPPoE, LTE 모뎀, IPv6 전용 망).
                NetContext direct = FindDirect(all, best, known);
                return direct != null ? direct : FindV6(all);
            }

            var ctx = new NetContext();
            ctx.IfIndex = pickIndex;
            ctx.Gateway = pickGw;
            ctx.Nic = pick;
            ctx.Wireless = pick.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            ctx.Description = pick.Description;
            if (pickIndex != best) ctx.Via = via;
            return ctx;
        }

        // 게이트웨이 없이 IPv4로 나가는 인터페이스. 공유기 자리에는 통신사의 첫 장비를, 그것도 응답이 없으면 내 주소를 넣는다.
        static NetContext FindDirect(NetworkInterface[] all, int best, NetContext known)
        {
            if (best < 0) return null;
            foreach (NetworkInterface n in all)
            {
                if (n.OperationalStatus != OperationalStatus.Up) continue;
                IPAddress own = null;
                try
                {
                    IPInterfaceProperties p = n.GetIPProperties();
                    IPv4InterfaceProperties v4 = p.GetIPv4Properties();
                    if (v4 == null || v4.Index != best) continue;
                    foreach (UnicastIPAddressInformation u in p.UnicastAddresses)
                    {
                        IPAddress a = u.Address;
                        if (a.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(a)) continue;
                        byte[] b = a.GetAddressBytes();
                        if (b[0] == 169 && b[1] == 254) continue;
                        own = a;
                        break;
                    }
                }
                catch { continue; }
                if (own == null) continue;

                var ctx = new NetContext();
                ctx.Direct = true;
                ctx.IfIndex = best;
                ctx.Nic = n;
                ctx.Wireless = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                ctx.Description = n.Description;
                // 감시 중에는 30초마다 불리므로, 같은 연결이면 첫 구간을 다시 찾지 않는다.
                if (known != null && known.Direct && !known.V6 && known.IfIndex == best && known.Gateway != null &&
                    (!known.SelfGateway || known.Gateway.Equals(own)))
                {
                    ctx.Gateway = known.Gateway;
                    ctx.SelfGateway = known.SelfGateway;
                    return ctx;
                }
                IPAddress first = FirstHop(IPAddress.Parse("8.8.8.8"));
                ctx.Gateway = first ?? own;
                ctx.SelfGateway = first == null;
                return ctx;
            }
            return null;
        }

        // 외부로 가는 길에서 핑에 응답하는 첫 장비 (3번째 구간까지만 본다). 없으면 null.
        static IPAddress FirstHop(IPAddress dest)
        {
            try
            {
                using (var ping = new Ping())
                {
                    byte[] buf = new byte[32];
                    for (int ttl = 1; ttl <= 3; ttl++)
                    {
                        PingReply r;
                        try { r = ping.Send(dest, 1000, buf, new PingOptions(ttl, true)); }
                        catch { continue; }
                        if (r.Status == IPStatus.Success) break;
                        if (r.Status != IPStatus.TtlExpired || r.Address == null) continue;
                        for (int i = 0; i < 2; i++)
                        {
                            try { if (ping.Send(r.Address, 1000).Status == IPStatus.Success) return r.Address; }
                            catch { }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        // IPv6로만 나가는 인터페이스: IPv6 게이트웨이와 공인 IPv6 주소가 둘 다 있는 첫 번째.
        static NetContext FindV6(NetworkInterface[] all)
        {
            foreach (NetworkInterface n in all)
            {
                try
                {
                    if (n.OperationalStatus != OperationalStatus.Up) continue;
                    if (n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    IPInterfaceProperties p = n.GetIPProperties();
                    IPAddress gw = null;
                    foreach (GatewayIPAddressInformation g in p.GatewayAddresses)
                    {
                        if (g.Address.AddressFamily == AddressFamily.InterNetworkV6 && !g.Address.Equals(IPAddress.IPv6Any))
                        {
                            gw = g.Address;   // 링크 로컬 주소라 범위 번호까지 그대로 써야 핑이 나간다
                            break;
                        }
                    }
                    if (gw == null) continue;
                    bool global = false;
                    foreach (UnicastIPAddressInformation u in p.UnicastAddresses)
                    {
                        if (IsGlobalV6(u.Address))
                        {
                            global = true;
                            break;
                        }
                    }
                    if (!global) continue;
                    IPv6InterfaceProperties v6 = p.GetIPv6Properties();
                    if (v6 == null) continue;

                    var ctx = new NetContext();
                    ctx.V6 = true;
                    ctx.IfIndex = v6.Index;
                    ctx.Gateway = gw;
                    ctx.Nic = n;
                    ctx.Wireless = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                    ctx.Description = n.Description;
                    return ctx;
                }
                catch { }
            }
            return null;
        }

        // 공인 IPv6 주소 (2000::/3).
        static bool IsGlobalV6(IPAddress a)
        {
            return a.AddressFamily == AddressFamily.InterNetworkV6 && (a.GetAddressBytes()[0] & 0xE0) == 0x20;
        }

        public static CheckResult Run(bool isAdmin)
        {
            var r = new CheckResult();
            List<Finding> f = r.Findings;
            if (!isAdmin)
            {
                f.Add(new Finding(Level.Warn, "관리자 권한 아님: 튈 때 어떤 프로그램이 인터넷을 많이 썼는지 알 수 없어요",
                    "아래 '관리자 권한으로 재시작'을 누르세요. 윈도우가 프로그램별 인터넷 사용량을 관리자에게만 알려 줘요"));
            }

            NetContext net = FindNet();
            r.Net = net;
            if (net == null)
            {
                f.Add(new Finding(Level.Warn, "인터넷 연결(기본 게이트웨이)을 찾지 못했어요", "랜선이나 와이파이 연결을 확인하세요. 연결되면 자동으로 시작해요"));
                GameSettings(r);
                return r;
            }

            r.Fix.NicName = net.Nic.Name;
            r.Fix.NicDescription = net.Description;
            // 공유기가 없으면 열어 볼 설정 페이지도 없다.
            r.Fix.Gateway = net.Direct || net.V6 ? null : net.Gateway.ToString();
            try
            {
                foreach (UnicastIPAddressInformation u in net.Nic.GetIPProperties().UnicastAddresses)
                {
                    if (net.V6)
                    {
                        if (!IsGlobalV6(u.Address)) continue;
                    }
                    else if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    r.Fix.Ip = u.Address.ToString();
                    break;
                }
                byte[] mac = net.Nic.GetPhysicalAddress().GetAddressBytes();
                if (mac.Length > 0) r.Fix.Mac = string.Join("-", mac.Select(b => b.ToString("X2")));
            }
            catch { }

            if (net.SelfGateway)
                f.Add(new Finding(Level.Info, "공유기 없이 인터넷에 바로 연결돼 있고 통신사 장비가 핑에 응답하지 않아요. 집 안과 회선 구간은 따로 나눠 보지 못해요", null));
            else if (net.Direct)
                f.Add(new Finding(Level.Info, "공유기 없이 인터넷에 바로 연결돼 있어요 (모뎀 직접 연결, LTE 등). '첫 구간'은 통신사의 첫 장비예요", null));
            else if (net.V6)
                f.Add(new Finding(Level.Info, "IPv6로만 연결돼 있어요. 외부 기준 서버도 IPv6 주소로 재요", null));

            // 전화 접속(PPPoE)이나 LTE 모뎀의 속도 값은 랜선 속도가 아니라서 랜 케이블 안내를 하지 않는다.
            bool dialUp = net.Direct && (net.Nic.NetworkInterfaceType == NetworkInterfaceType.Ppp ||
                net.Nic.NetworkInterfaceType == NetworkInterfaceType.Wwanpp || net.Nic.NetworkInterfaceType == NetworkInterfaceType.Wwanpp2);
            if (net.Wireless)
            {
                f.Add(new Finding(Level.Warn, "무선(와이파이) 연결: " + net.Nic.Name,
                    "가능하면 유선으로. 와이파이는 간섭과 백그라운드 스캔 때문에 주기적으로 튑니다"));
            }
            else if (!dialUp)
            {
                long mbps = 0;
                try { mbps = net.Nic.Speed / 1000000; } catch { }
                r.Fix.LinkMbps = mbps;
                if (mbps > 0 && mbps < 1000)
                {
                    f.Add(new Finding(Level.Warn, "유선 링크 속도 " + mbps + " Mbps (1 Gbps 아님)",
                        net.Direct
                            ? "랜 케이블 교체(CAT5e 이상). 모뎀이나 랜카드가 원래 100M 제품이면 정상"
                            : "랜 케이블 교체(CAT5e 이상), 공유기 다른 포트에 꽂기. 공유기나 랜카드가 원래 100M 제품이면 정상"));
                }
                else if (mbps >= 1000)
                {
                    f.Add(new Finding(Level.Ok, "유선 링크 속도 " + mbps + " Mbps", null));
                }
            }

            string name = null;
            bool hardware = true;
            try
            {
                Wmi(StdCim, "SELECT Name, HardwareInterface FROM MSFT_NetAdapter WHERE InterfaceIndex=" + net.IfIndex, o =>
                {
                    name = o["Name"] as string;
                    object hw = o["HardwareInterface"];
                    if (hw is bool) hardware = (bool)hw;
                });
            }
            catch { }

            string desc = net.Description ?? "";
            if (!hardware) f.Add(new Finding(Level.Info, "가상 어댑터 경유(" + desc + "): 실제 랜카드 설정은 점검되지 않아요", null));
            if (desc.IndexOf("USB", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                r.Fix.UsbNic = true;
                f.Add(new Finding(Level.Info, "USB 랜 어댑터 사용(" + desc + "): 메인보드 내장 랜보다 지연 변동이 클 수 있어요", null));
            }

            if (name != null)
            {
                r.Fix.AdapterName = name;
                string where = " WHERE Name='" + WqlEscape(name) + "'";
                try
                {
                    var on = new List<string>();
                    Wmi(StdCim, "SELECT DisplayName, DisplayValue, RegistryKeyword, RegistryValue FROM MSFT_NetAdapterAdvancedPropertySettingData" + where, o =>
                    {
                        string kw = o["RegistryKeyword"] as string ?? "";
                        string dn = o["DisplayName"] as string ?? "";
                        string dv = o["DisplayValue"] as string ?? "";
                        string[] rv = o["RegistryValue"] as string[];
                        if ((PowerKeyword.IsMatch(kw) || PowerName.IsMatch(dn)) && !NotPower.IsMatch(kw) &&
                            rv != null && rv.Length > 0 && rv[0] != "0")
                        {
                            on.Add(dn + "=" + dv);
                            r.Fix.PowerKeywords.Add(kw);
                        }
                    });
                    r.Fix.PowerRead = true;
                    if (on.Count > 0)
                    {
                        f.Add(new Finding(Level.Warn, "랜카드 절전 기능 켜짐: " + string.Join(", ", on),
                            "장치 관리자 > 네트워크 어댑터 > " + desc + " > 속성 > 고급 탭에서 위 항목을 '사용 안 함'으로. 또는 최적화 화면의 '고치기'"));
                        r.PowerSaving = true;
                        r.Fix.PowerText = string.Join(", ", on);
                    }
                    else
                    {
                        f.Add(new Finding(Level.Ok, "랜카드 절전 기능 꺼짐", null));
                    }
                }
                catch
                {
                    f.Add(new Finding(Level.Info, "랜카드 고급 설정을 읽지 못했어요", null));
                }

                // 값: 0 지원 안 함, 1 꺼짐, 2 켜짐. USB 어댑터 등은 조회 자체가 실패한다.
                try
                {
                    int allow = 0;
                    Wmi(StdCim, "SELECT AllowComputerToTurnOffDevice FROM MSFT_NetAdapterPowerManagementSettingData" + where, o =>
                    {
                        object v = o["AllowComputerToTurnOffDevice"];
                        if (v != null) allow = Convert.ToInt32(v);
                    });
                    if (allow == 2)
                    {
                        f.Add(new Finding(Level.Warn, "전원 관리: 컴퓨터가 랜카드를 끌 수 있게 설정됨",
                            "장치 관리자 > " + desc + " > 속성 > 전원 관리 탭에서 '전원을 절약하기 위해 컴퓨터가 이 장치를 끌 수 있음' 체크 해제. 또는 최적화 화면의 '고치기'"));
                        r.Fix.PowerMgmtOn = true;
                    }
                }
                catch { }
            }

            try
            {
                IPv4InterfaceStatistics st = net.Nic.GetIPv4Statistics();
                long errors = st.IncomingPacketsWithErrors + st.OutgoingPacketsWithErrors;
                if (errors > 0)
                    f.Add(new Finding(Level.Warn, "랜카드 오류 패킷 누적 " + errors + "개 (부팅 후)", "케이블이나 랜카드 불량 가능성. 케이블 교체 후 재부팅해서 다시 확인"));
                else
                    f.Add(new Finding(Level.Ok, "랜카드 오류 패킷 없음", null));
            }
            catch { }

            try
            {
                int mode = -1;
                Wmi(DoNs, "SELECT DownloadMode FROM MSFT_DeliveryOptimizationConfig", o =>
                {
                    object v = o["DownloadMode"];
                    if (v != null) mode = Convert.ToInt32(v);
                });
                r.Fix.DoRead = mode >= 0;
                if (mode == 2 || mode == 3)
                {
                    f.Add(new Finding(Level.Warn, "윈도우 전송 최적화가 인터넷의 다른 PC로 업로드 허용(" + DoModeName(mode) + ")",
                        "설정 > Windows 업데이트 > 고급 옵션 > 전송 최적화 > '다른 PC에서 다운로드 허용' 끄기. 또는 최적화 화면의 '고치기'"));
                    r.Fix.DoInternet = true;
                }
                else if (mode >= 0)
                {
                    f.Add(new Finding(Level.Ok, "윈도우 전송 최적화: 인터넷 업로드 안 함(" + DoModeName(mode) + ")", null));
                }
            }
            catch { }

            var running = new List<string>();
            // 프로세스 목록은 한 번만 받아 이름으로 찾는다.
            var procNames = new Dictionary<int, string>();
            Native.ProcessNames(procNames);
            var nameSet = new HashSet<string>(procNames.Values, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < HeavyApps.GetLength(0); i++)
            {
                if (nameSet.Contains(HeavyApps[i, 0]) && !running.Contains(HeavyApps[i, 1])) running.Add(HeavyApps[i, 1]);
            }
            if (running.Count > 0)
            {
                f.Add(new Finding(Level.Info, "백그라운드 업/다운로드 가능 프로그램 실행 중: " + string.Join(", ", running),
                    "게임 중에는 종료하거나 동기화/다운로드 일시중지"));
            }
            GameSettings(r);
            return r;
        }

        // 게임 전 점검의 PC 설정만 (주사율·마우스가 바뀌었을 때). 인터넷·랜카드는 읽지 않는다.
        public static CheckResult RunPc()
        {
            var r = new CheckResult();
            GameSettings(r);
            return r;
        }

        // 게임 전에 확인할 윈도우 설정. 전부 읽기만 한다 (고치기는 최적화 화면의 버튼). 인터넷이 없어도 한다.
        static void GameSettings(CheckResult r)
        {
            List<Finding> f = r.PcFindings;
            r.Fix.Checked = true;

            try
            {
                var low = new List<string>();
                var ok = new List<string>();
                foreach (System.Windows.Forms.Screen s in System.Windows.Forms.Screen.AllScreens)
                {
                    int cur, max;
                    if (!Native.RefreshRates(s.DeviceName, out cur, out max)) continue;
                    string digits = new string(s.DeviceName.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
                    string name = s.Primary ? "주 모니터" : "모니터 " + digits;
                    // 59/60Hz처럼 표기만 다른 것은 같은 것으로 본다.
                    if (max >= cur + 10) low.Add(name + " " + cur + "Hz (" + max + "Hz 가능)");
                    else ok.Add(name + " " + cur + "Hz");
                }
                if (low.Count > 0)
                {
                    r.Fix.RefreshText = string.Join(", ", low);
                    f.Add(new Finding(Level.Warn, "모니터 주사율이 최대가 아님: " + r.Fix.RefreshText,
                        "주사율이 높을수록 화면이 부드럽고 입력이 빨리 보여요. 설정 > 시스템 > 디스플레이 > 고급 디스플레이 > 새로 고침 빈도에서 가장 높은 값으로. 또는 최적화 화면의 '설정 열기'"));
                }
                else if (ok.Count > 0) f.Add(new Finding(Level.Ok, "모니터 주사율 최대로 사용 중: " + string.Join(", ", ok), null));
            }
            catch { }

            try
            {
                if (SysConfig.MouseAccelOn())
                {
                    f.Add(new Finding(Level.Warn, "마우스 가속(포인터 정확도 높이기)이 켜져 있음",
                        "마우스를 빨리 움직이면 더 멀리 가서 조준이 일정하지 않아요. 롤처럼 윈도우 커서를 쓰는 게임에 영향이 커요(발로란트처럼 원시 입력을 쓰는 게임은 영향 없음). " +
                        "설정 > 마우스 > 추가 마우스 설정 > 포인터 옵션에서 끄기. 또는 최적화 화면의 '고치기'"));
                    r.Fix.MouseAccel = true;
                }
                else f.Add(new Finding(Level.Ok, "마우스 가속 꺼짐", null));
            }
            catch { }

            try
            {
                if (SysConfig.WindowsGameModeOff())
                {
                    f.Add(new Finding(Level.Warn, "윈도우 게임 모드가 꺼져 있음",
                        "켜 두면 게임 중에 윈도우 업데이트가 드라이버를 설치하거나 다시 시작 알림을 띄우지 않아요. 설정 > 게임 > 게임 모드 켜기. 또는 최적화 화면의 '고치기'"));
                    r.Fix.WinGameModeOff = true;
                }
                else f.Add(new Finding(Level.Ok, "윈도우 게임 모드 켜짐", null));
            }
            catch { }

            try
            {
                if (SysConfig.BackgroundRecordingOn())
                {
                    f.Add(new Finding(Level.Warn, "Xbox Game Bar 백그라운드 녹화가 켜져 있음",
                        "게임 중 계속 녹화해 두느라 그래픽카드와 디스크를 써서 프레임이 떨어질 수 있어요. 설정 > 게임 > 캡처 > '발생한 내용 녹화' 끄기. 또는 최적화 화면의 '고치기'"));
                    r.Fix.GameBarRecording = true;
                }
                else f.Add(new Finding(Level.Ok, "Xbox Game Bar 백그라운드 녹화 꺼짐", null));
            }
            catch { }
        }

        static string DoModeName(int mode)
        {
            switch (mode)
            {
                case 0: return "HTTP만";
                case 1: return "LAN";
                case 2: return "그룹";
                case 3: return "인터넷";
                case 99: return "단순";
                case 100: return "우회";
                default: return mode.ToString();
            }
        }

        // 외부까지 가는 길에서 '통신사 첫 구간'을 찾는다: 인터넷 회선을 건너 처음 나오는 통신사 장비.
        // 처음 나오는 공인 IP 앞의 사설 IP는 집 안(이중 공유기 등)일 수 있어 건너뛴다. 공인 IP여도 공유기만큼 가까우면 통신사가 건물 안에 둔 장비라 건너뛴다:
        // 회선은 그 뒤에 있어서, 그런 장비로 재면 회선이 꽉 차서 늘어난 핑이 '통신사 너머'로 보이고 집에서 못 고친다고 하게 된다.
        // direct: 그 장비에 직접 핑을 보내도 답한다. false면 핑에는 답하지 않아서 TTL을 줄여 보내는 방법으로만 잴 수 있다. 찾지 못하면 null.
        public static RouteHop FindIspHop(IPAddress gateway, IPAddress dest, Func<bool> cancel, out bool direct)
        {
            direct = false;
            bool v4 = dest.AddressFamily == AddressFamily.InterNetwork;
            RouteHop[] route = v4 ? RouteTrace.Run(dest, 3, true, cancel) : RouteV6(dest, cancel);
            double least = GatewayRtt(route, gateway), rtt;
            // 와이파이가 바빠서 경로를 잴 때 공유기까지 느렸다면, 그 값과 견주어서는 통신사 장비가 모두 '가까운 장비'로 보인다. 같은 때의 값끼리 견준다.
            Answers(gateway, 0, out rtt);
            if (!double.IsNaN(rtt) && !(least <= rtt)) least = rtt;
            foreach (RouteHop h in AfterLine(route, gateway))
            {
                if (cancel()) break;
                direct = Answers(h.Address, 0, out rtt);
                if (direct && rtt - least < 1) continue;   // 경로를 잴 때만 늦게 답했을 뿐 실제로는 가까운 장비
                if (direct || (v4 && Answers(dest, h.Ttl, out rtt))) return h;
            }
            direct = false;
            return null;
        }

        static double GatewayRtt(RouteHop[] route, IPAddress gateway)
        {
            RouteHop h = route.FirstOrDefault(x => gateway.Equals(x.Address));
            return h == null ? 0 : h.Rtt;
        }

        // 회선 너머의 통신사 장비들, 가까운 것부터. IPv6 경로에는 시간이 없어서 여기서는 거리로 거르지 않는다.
        internal static IEnumerable<RouteHop> AfterLine(RouteHop[] route, IPAddress gateway)
        {
            double least = GatewayRtt(route, gateway);
            bool isp = false;
            foreach (RouteHop h in route)
            {
                if (h.Reached || h.Ttl > 8) yield break;
                if (h.Address == null || h.Address.Equals(gateway) || (!isp && IsPrivate(h.Address))) continue;
                isp = true;
                if (!(h.Rtt - least < 1)) yield return h;
            }
        }

        // 공유기를 재는 방법: 0 = 직접, 1 = 핑에는 답하지 않아 TTL로. 둘 다 안 되면 0 (응답 없는 대상으로 남는다).
        public static int GatewayTtl(NetContext net, IPAddress dest)
        {
            double rtt;
            if (net.Direct || net.V6 || dest.AddressFamily != AddressFamily.InterNetwork || Answers(net.Gateway, 0, out rtt)) return 0;
            return Answers(dest, 1, out rtt) ? 1 : 0;
        }

        // 네 번 가운데 세 번은 답하는지. 매초 보낼 것이라 어쩌다 한 번 답하는 장비는 쓰지 않는다. least: 가장 빠른 응답.
        static bool Answers(IPAddress to, int ttl, out double least)
        {
            int missed = 0;
            least = double.NaN;
            using (var pinger = new Pinger(ttl))
            {
                for (int i = 0; i < 4 && missed < 2; i++)
                {
                    double rtt;
                    pinger.Send(to, 1000);
                    if (!pinger.Take(2000, out rtt) || double.IsNaN(rtt)) missed++;
                    else if (!(rtt >= least)) least = rtt;
                }
            }
            return missed < 2;
        }

        // IPv6에서는 TTL을 정해 한꺼번에 보내는 방법(RouteTrace)을 쓸 수 없어 한 구간씩 찾는다.
        static RouteHop[] RouteV6(IPAddress dest, Func<bool> cancel)
        {
            var hops = new List<RouteHop>();
            using (var ping = new Ping())
            {
                byte[] buf = new byte[32];
                for (int ttl = 1; ttl <= 8 && !cancel(); ttl++)
                {
                    PingReply r;
                    try { r = ping.Send(dest, 1000, buf, new PingOptions(ttl, true)); }
                    catch { continue; }
                    if (r.Status == IPStatus.Success) break;
                    if (r.Status == IPStatus.TtlExpired && r.Address != null) hops.Add(new RouteHop { Ttl = ttl, Address = r.Address });
                }
            }
            return hops.ToArray();
        }

        // 네트워크를 구분하는 짧은 부호. 같은 공유기에 같은 방식(유선, 무선, VPN)으로 연결돼 있으면 같다.
        // 기록 파일에 공유기의 MAC 주소를 그대로 적지 않으려고 짧은 값(FNV-1a)으로 줄인다.
        // ask: 윈도우가 공유기의 MAC 주소를 모르면 물어본다. sure: 그 주소로 만들었다. 알아내지 못하면 IP 주소로 만드는데, 그건 집집마다 같을 수 있다.
        public static string NetworkId(NetContext net, bool ask, out bool sure)
        {
            byte[] mac = net.Direct || net.V6 ? null : Native.MacOf(net.Gateway, net.IfIndex, ask);
            sure = mac != null || net.Direct || net.V6;
            string key = (mac != null ? BitConverter.ToString(mac) : net.Direct ? net.Description : net.Gateway.ToString()) + (net.Wireless ? "/w" : "/l") +
                (net.Via.Length > 0 ? "/" + net.Via : "");
            uint h = 2166136261;
            foreach (char c in key) h = unchecked((h ^ c) * 16777619);
            return h.ToString("x8");
        }

        public static bool IsPrivate(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            // IPv6: 링크 로컬, 사설(fc00::/7), 자기 자신.
            if (b.Length == 16) return ip.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC || IPAddress.IsLoopback(ip);
            if (b.Length != 4) return false;
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }

        // IPv6 전용 망에서 IPv4로 적힌 기준 서버 대신 쓸, 같은 서버의 IPv6 주소.
        static readonly string[,] V6Twins =
        {
            { "8.8.8.8", "2001:4860:4860::8888" }, { "8.8.4.4", "2001:4860:4860::8844" },
            { "1.1.1.1", "2606:4700:4700::1111" }, { "1.0.0.1", "2606:4700:4700::1001" },
            { "9.9.9.9", "2620:fe::fe" },
            { "208.67.222.222", "2620:119:35::35" }, { "208.67.220.220", "2620:119:53::53" },
        };

        static IPAddress ResolveV6(string name)
        {
            IPAddress a;
            if (IPAddress.TryParse(name, out a))
            {
                if (a.AddressFamily == AddressFamily.InterNetworkV6) return a;
                string v4 = a.ToString();
                for (int i = 0; i < V6Twins.GetLength(0); i++)
                {
                    if (V6Twins[i, 0] == v4) return IPAddress.Parse(V6Twins[i, 1]);
                }
                return null;
            }
            try
            {
                return Dns.GetHostAddresses(name).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetworkV6 && !x.IsIPv6LinkLocal);
            }
            catch { return null; }
        }

        public static IPAddress Resolve(string name, bool v6 = false)
        {
            if (v6) return ResolveV6(name);
            IPAddress a;
            if (IPAddress.TryParse(name, out a)) return a.AddressFamily == AddressFamily.InterNetwork ? a : null;
            try
            {
                return Dns.GetHostAddresses(name).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork);
            }
            catch { return null; }
        }

        // svchost 안에 어떤 서비스가 돌고 있는지 (범인 표시용).
        public static Dictionary<int, List<string>> ServicesByPid()
        {
            var map = new Dictionary<int, List<string>>();
            // 서비스 관리자에 직접 묻고, 안 될 때만 WMI를 쓴다.
            if (Native.RunningServices(map)) return map;
            try
            {
                Wmi(@"root\cimv2", "SELECT Name, ProcessId FROM Win32_Service WHERE State='Running'", o =>
                {
                    int pid = Convert.ToInt32(o["ProcessId"]);
                    List<string> list;
                    if (!map.TryGetValue(pid, out list)) map[pid] = list = new List<string>();
                    list.Add(o["Name"] as string ?? "");
                });
            }
            catch { }
            return map;
        }

        // 윈도우 업데이트(전송 최적화)가 지금 내려받는 중이면 호출한 앱 이름들.
        public static string DeliveryOptimizationDownloading()
        {
            try
            {
                var apps = new List<string>();
                Wmi(DoNs, "SELECT Status, PredefinedCallerApplication FROM MSFT_DeliveryOptimizationFile", o =>
                {
                    object st = o["Status"];
                    if (st != null && Convert.ToInt32(st) == 0)
                    {
                        string app = o["PredefinedCallerApplication"] as string ?? "알 수 없음";
                        if (!apps.Contains(app)) apps.Add(app);
                    }
                });
                return apps.Count > 0 ? string.Join(", ", apps) : null;
            }
            catch { return null; }
        }

        static void Wmi(string ns, string query, Action<ManagementBaseObject> each)
        {
            using (var searcher = new ManagementObjectSearcher(ns, query))
            {
                // WMI 서비스나 랜카드 드라이버가 멈춰 있으면 끝없이 기다리게 된다. 시간이 넘으면 예외가 나고 부른 쪽이 '읽지 못함'으로 처리한다.
                searcher.Options.Timeout = TimeSpan.FromSeconds(30);
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementBaseObject o in results)
                    {
                        using (o) each(o);
                    }
                }
            }
        }

        static string WqlEscape(string s)
        {
            return s.Replace("\\", "\\\\").Replace("'", "\\'");
        }
    }
}
