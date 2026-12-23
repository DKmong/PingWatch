using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace PingWatch
{
    // 포터블: 설정과 로그는 exe 옆에 둔다. 다만 관리자 권한 여부에 따라 폴더가 갈리면 설정과 게임 모드 상태 파일이
    // 둘로 나뉘므로, 폴더는 쓰기 가능 여부가 아니라 아래 순서로 고른다.
    //   1) exe가 Program Files·Windows 아래면 항상 %LOCALAPPDATA%\PingWatch (exe 옆에 있던 파일은 한 번 옮겨 온다)
    //   2) exe 옆에 PingWatch.ini가 이미 있으면 exe 폴더
    //   3) %LOCALAPPDATA%\PingWatch에 파일이 이미 있으면 그 폴더
    //   4) 둘 다 처음이면 exe 폴더에 써 보고, 안 되면 %LOCALAPPDATA%\PingWatch
    // %LOCALAPPDATA%는 윈도우 세션에 로그온한 계정의 것을 쓴다 (다른 관리자 계정으로 권한을 올려 켜도 같은 폴더가 되도록).
    sealed class Settings
    {
        public string[] Targets = { "8.8.8.8", "1.1.1.1" };
        public int SpikeMs = 40;
        public int IntervalMs = 1000;
        public bool StartInTray;

        // 게임 모드는 사용자가 직접 켜고 끈다 (최적화 화면의 '지금 켜기', 트레이 메뉴). 게임을 알아보고 스스로 켜지지는 않는다.
        // Games는 게임 모드가 제한에서 빼 주는 게임이다. 버벅임 기록과 우선 표시도 이 목록을 쓴다.
        public string[] Games = { "League of Legends.exe", "VALORANT-Win64-Shipping.exe" };
        // 와이파이로 연결돼 있으면 게임 모드가 Games가 보내는 패킷에 우선 표시(DSCP)를 붙인다. 무선 구간에서만 효과가 있어 유선에서는 붙이지 않는다.
        public bool GamePriority = true;
        public string[] LimitApps =
        {
            "steam.exe", "OneDrive.exe", "Dropbox.exe", "GoogleDriveFS.exe", "MEGAsync.exe", "EpicGamesLauncher.exe",
            "Battle.net.exe", "EADesktop.exe", "upc.exe", "qbittorrent.exe", "uTorrent.exe", "BitTorrent.exe",
        };
        public int LimitMbps = 2;
        public bool AutoLimit = true;
        // 자동 제한에서 뺄 프로그램: 방송·음성처럼 게임 중에도 업로드가 필요한 것. 이름이 틀려도 해가 없다(안 걸릴 뿐).
        public string[] NeverLimit = { "obs64.exe", "obs32.exe", "Discord.exe", "PRISMLiveStudio.exe", "XSplit.Core.exe" };
        // 게임 모드가 켜져 있는 동안 윈도우 전원 계획을 '고성능'으로. 원래 '균형 조정'·'절전'일 때만 바꾸고, 이미 고성능이거나 직접 고른 계획이면 그대로 둔다.
        // (노트북은 발열·배터리 소모가 늘어 끌 수 있게 둔다)
        public bool PowerBoost = true;
        // 관리자 권한으로 켜져 있으면 설치된 게임 등록과 게임 전 점검 고치기를 앱이 알아서 한다 (앱을 켤 때마다 한 번).
        public bool AutoSetup = true;
        // 아래 둘은 앱이 남기는 기록. 자동으로 다시 손대지 않을 점검 항목(FixItem.Kind)과 자동 등록에서 이미 본 게임.
        public string[] AutoSetupDone = new string[0];
        public string[] AutoGamesSeen = new string[0];
        // 기록 폴더(logs)를 며칠 동안 둘지. 0이면 지우지 않는다.
        public int LogKeepDays = 30;
        // 하루에 한 번 GitHub에서 새 버전을 확인한다 (설치는 사용자가 누를 때만).
        public bool UpdateCheck = true;
        // 등록한 게임이 끝나면 그동안의 튐과 버벅임을 풍선으로 한 번 정리해 준다. 아무 일도 없었으면 알리지 않는다.
        public bool GameReport = true;
        // 설정 파일이 있는데 읽지 못했다. 이때의 값은 기본값이 섞여 있어서 앱이 알아서 저장하면 안 된다 (파일에는 남기지 않는다).
        public bool LoadFailed;

        public Settings Clone()
        {
            var c = (Settings)MemberwiseClone();
            c.Targets = (string[])Targets.Clone();
            c.Games = (string[])Games.Clone();
            c.LimitApps = (string[])LimitApps.Clone();
            c.NeverLimit = (string[])NeverLimit.Clone();
            c.AutoSetupDone = (string[])AutoSetupDone.Clone();
            c.AutoGamesSeen = (string[])AutoGamesSeen.Clone();
            c.LoadFailed = false;   // 복사본은 저장하려고 만드는 것이라, 저장된 뒤에는 파일과 같다
            return c;
        }

        public static readonly string AppDir = AppDomain.CurrentDomain.BaseDirectory;
        public static readonly string DataDir = PickDataDir();

        public static string FilePath { get { return Path.Combine(DataDir, "PingWatch.ini"); } }
        public static string LogRoot { get { return Path.Combine(DataDir, "logs"); } }

        const string IniName = "PingWatch.ini";
        const string StateName = "PingWatch.gamemode";
        static readonly char[] InvalidPathChars = Path.GetInvalidPathChars();

        // 정적 초기화에서 불리므로 어떤 경우에도 예외를 내보내지 않는다.
        static string PickDataDir()
        {
            try { return PickDataDirCore(); }
            catch { }
            try { return Path.GetTempPath(); }
            catch { return AppDir; }
        }

        static string PickDataDirCore()
        {
            string local = null;
            try
            {
                string root = SessionLocalAppData();
                if (!string.IsNullOrEmpty(root)) local = Path.Combine(root, "PingWatch");
            }
            catch { }

            if (IsProtectedDir(AppDir))
            {
                string dir = EnsureLocalDir(local);
                string exeIni = Path.Combine(AppDir, IniName);
                if (!File.Exists(Path.Combine(dir, IniName)) && File.Exists(exeIni))
                {
                    // ini가 옮겨졌는지로 '한 번'을 가리므로 상태 파일을 먼저 옮긴다.
                    try
                    {
                        string exeState = Path.Combine(AppDir, StateName);
                        string state = Path.Combine(dir, StateName);
                        if (File.Exists(exeState) && !File.Exists(state)) File.Copy(exeState, state, false);
                    }
                    catch { }
                    CopyRecords(AppDir, dir);
                    try { File.Copy(exeIni, Path.Combine(dir, IniName), false); }
                    catch { }
                }
                return dir;
            }

            if (File.Exists(Path.Combine(AppDir, IniName))) return AppDir;
            if (local != null && (File.Exists(Path.Combine(local, IniName)) || File.Exists(Path.Combine(local, StateName))))
                return EnsureLocalDir(local);

            string probe = Path.Combine(AppDir, ".pingwatch-write-test");
            try { File.WriteAllText(probe, ""); }
            catch { return EnsureLocalDir(local); }
            try { File.Delete(probe); }
            catch { }
            return AppDir;
        }

        // 폴더째 Program Files로 옮긴 경우: 지난 기록과 거기서 배운 평소값도 이어 쓰게 함께 가져온다.
        static void CopyRecords(string from, string to)
        {
            try
            {
                string history = Path.Combine(from, "history.csv"), copy = Path.Combine(to, "history.csv");
                if (File.Exists(history) && !File.Exists(copy)) File.Copy(history, copy, false);
            }
            catch { }
            try
            {
                string logs = Path.Combine(from, "logs");
                if (!Directory.Exists(logs)) return;
                foreach (string dir in Directory.GetDirectories(logs))
                {
                    string target = Path.Combine(to, "logs", Path.GetFileName(dir));
                    Directory.CreateDirectory(target);
                    foreach (string file in Directory.GetFiles(dir))
                    {
                        string copy = Path.Combine(target, Path.GetFileName(file));
                        try { if (!File.Exists(copy)) File.Copy(file, copy, false); }
                        catch { }   // 하나를 못 옮겨도 나머지는 계속
                    }
                }
            }
            catch { }
        }

        // 세션에 로그온한 계정의 Local AppData. 프로세스 계정과 같거나 알아내지 못하면 프로세스 계정의 폴더.
        static string SessionLocalAppData()
        {
            string own = null;
            try { own = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); }
            catch { }
            try
            {
                // 계정이 같으면(같은 계정의 UAC 승격 포함) null이라 레지스트리를 건드리지 않는다.
                string sid = Native.SessionUserSid();
                if (sid == null) return own;
                string path = null;
                using (RegistryKey key = Registry.Users.OpenSubKey(sid + @"\Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders"))
                {
                    if (key != null) path = key.GetValue("Local AppData") as string;
                }
                if (string.IsNullOrEmpty(path))
                {
                    using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid))
                    {
                        string profile = key == null ? null : key.GetValue("ProfileImagePath") as string;
                        if (!string.IsNullOrEmpty(profile))
                            path = Path.Combine(Environment.ExpandEnvironmentVariables(profile), @"AppData\Local");
                    }
                }
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path)) return path;
            }
            catch { }
            return own;
        }

        // 실행 파일이 관리자만 고칠 수 있는 폴더에 있는가.
        public static bool ExeProtected { get { return IsProtectedDir(AppDir); } }

        // 관리자만 쓸 수 있는 시스템 폴더 아래인가. 32비트로 돌면 ProgramFiles가 x86 쪽을 가리키므로 ProgramW6432도 본다.
        static bool IsProtectedDir(string dir)
        {
            string[] roots;
            try
            {
                roots = new[]
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    Environment.GetEnvironmentVariable("ProgramW6432"),
                };
            }
            catch { return false; }
            string full;
            try { full = WithSeparator(Path.GetFullPath(dir)); }
            catch { return false; }
            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                try
                {
                    if (full.StartsWith(WithSeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch { }
            }
            return false;
        }

        static string WithSeparator(string path)
        {
            return path.TrimEnd('\\', '/') + "\\";
        }

        // %LOCALAPPDATA%\PingWatch를 만들 수 없으면 임시 폴더로 물러난다.
        static string EnsureLocalDir(string local)
        {
            try
            {
                if (local != null)
                {
                    Directory.CreateDirectory(local);
                    return local;
                }
            }
            catch { }
            try
            {
                string temp = Path.Combine(Path.GetTempPath(), "PingWatch");
                Directory.CreateDirectory(temp);
                return temp;
            }
            catch { }
            return Path.GetTempPath();
        }

        public static Settings Load()
        {
            var s = new Settings();
            // 시작할 때 백신·동기화 프로그램이 파일을 잠깐 잡고 있을 수 있어 몇 번 다시 읽어 본다.
            string[] lines = null;
            for (int attempt = 0; lines == null; attempt++)
            {
                try
                {
                    if (!File.Exists(FilePath)) return s;
                    lines = File.ReadAllLines(FilePath, Encoding.UTF8);
                }
                catch
                {
                    if (attempt >= 2)
                    {
                        s.LoadFailed = true;
                        return s;
                    }
                    Thread.Sleep(100);
                }
            }
            string[] oldCompetitive = null;   // 예전 설정 파일의 경쟁 게임 목록
            try
            {
                foreach (string raw in lines)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string val = line.Substring(eq + 1).Trim();
                    int n;
                    switch (key)
                    {
                        case "targets":
                            string[] t = ParseTargets(val);
                            if (t.Length > 0) s.Targets = t;
                            break;
                        case "spikems":
                            if (int.TryParse(val, out n)) s.SpikeMs = Clamp(n, 5, 1000);
                            break;
                        case "intervalms":
                            if (int.TryParse(val, out n)) s.IntervalMs = Clamp(n, 200, 10000);
                            break;
                        case "startintray":
                            s.StartInTray = IsOn(val);
                            break;
                        case "games":
                            s.Games = ParseExeList(val);
                            break;
                        case "competitivegames":
                            oldCompetitive = ParseExeList(val);
                            break;
                        case "gamepriority":
                            s.GamePriority = IsOn(val);
                            break;
                        case "powerboost":
                            s.PowerBoost = IsOn(val);
                            break;
                        case "limitapps":
                            s.LimitApps = ParseExeList(val);
                            break;
                        case "limitmbps":
                            if (int.TryParse(val, out n)) s.LimitMbps = Clamp(n, 1, 1000);
                            break;
                        case "autolimit":
                            s.AutoLimit = IsOn(val);
                            break;
                        case "neverlimit":
                            s.NeverLimit = ParseExeList(val);
                            break;
                        case "autosetup":
                            s.AutoSetup = IsOn(val);
                            break;
                        case "autosetupdone":
                            s.AutoSetupDone = val.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(x => x.Trim().ToLowerInvariant())
                                .Where(x => x.Length > 0)
                                .Distinct()
                                .ToArray();
                            break;
                        case "autogamesseen":
                            s.AutoGamesSeen = ParseExeList(val);
                            break;
                        case "logkeepdays":
                            if (int.TryParse(val, out n)) s.LogKeepDays = Clamp(n, 0, 3650);
                            break;
                        case "updatecheck":
                            s.UpdateCheck = IsOn(val);
                            break;
                        case "gamereport":
                            s.GameReport = IsOn(val);
                            break;
                    }
                }
            }
            catch { s.LoadFailed = true; }
            // 예전에는 게임 목록이 일반·경쟁 둘이었다. 지금은 하나라 합친다 (다음에 저장하면 Games만 남는다).
            if (oldCompetitive != null) s.Games = oldCompetitive.Concat(s.Games).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return s;
        }

        public void Save()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# PingWatch 설정 (앱의 설정 화면에서 바꾸는 것을 권장)");
            sb.AppendLine("# 외부 기준 서버, 쉼표로 여러 개. 전부 동시에 튈 때만 '튐'으로 봅니다.");
            sb.AppendLine("Targets=" + string.Join(",", Targets));
            sb.AppendLine("# 외부 핑이 평소보다 이만큼(ms) 늘면 '튐'");
            sb.AppendLine("SpikeMs=" + SpikeMs);
            sb.AppendLine("# 측정 간격(ms)");
            sb.AppendLine("IntervalMs=" + IntervalMs);
            sb.AppendLine("# 1이면 실행할 때 창 없이 트레이로 시작");
            sb.AppendLine("StartInTray=" + (StartInTray ? "1" : "0"));
            sb.AppendLine("# 게임 모드는 직접 켜고 끕니다 (최적화 화면의 '지금 켜기' 또는 트레이 메뉴, 관리자 권한 필요)");
            sb.AppendLine("# 게임 실행 파일, 쉼표로 여러 개. 게임 모드가 제한에서 빼 주고, 이 게임이 켜져 있는 동안 버벅임을 기록합니다");
            sb.AppendLine("Games=" + string.Join(",", Games));
            sb.AppendLine("# 1이면 와이파이로 연결돼 있을 때 게임 모드가 위 게임이 보내는 패킷에 우선 표시(DSCP 46)를 붙임 (유선에서는 붙이지 않음)");
            sb.AppendLine("GamePriority=" + (GamePriority ? "1" : "0"));
            sb.AppendLine("# 게임 모드가 켜져 있는 동안 업로드를 제한할 프로그램, 쉼표로 여러 개");
            sb.AppendLine("LimitApps=" + string.Join(",", LimitApps));
            sb.AppendLine("# 위 프로그램들의 업로드 상한(Mbps)");
            sb.AppendLine("LimitMbps=" + LimitMbps);
            sb.AppendLine("# 1이면 게임 모드가 켜져 있는 동안 업로드를 많이 하는 프로그램을 찾아 자동으로 제한 (관리자 권한 필요)");
            sb.AppendLine("AutoLimit=" + (AutoLimit ? "1" : "0"));
            sb.AppendLine("# 자동 제한에서 뺄 프로그램 (방송, 음성 채팅 등)");
            sb.AppendLine("NeverLimit=" + string.Join(",", NeverLimit));
            sb.AppendLine("# 1이면 게임 모드가 켜져 있는 동안 전원 계획을 고성능으로 (원래 균형 조정·절전일 때만, 끄면 원래대로)");
            sb.AppendLine("PowerBoost=" + (PowerBoost ? "1" : "0"));
            sb.AppendLine("# 1이면 관리자 권한으로 켰을 때 게임 등록(설치된 게임, 하고 있는 게임)과 게임 전 점검 고치기를 자동으로");
            sb.AppendLine("AutoSetup=" + (AutoSetup ? "1" : "0"));
            sb.AppendLine("# 아래 둘은 앱이 남기는 기록입니다.");
            sb.AppendLine("# 자동으로 다시 고치지 않을 점검 항목. 여기서 항목을 지우면 다음에 켤 때 그 항목을 다시 자동으로 고칩니다.");
            sb.AppendLine("AutoSetupDone=" + string.Join(",", AutoSetupDone));
            sb.AppendLine("# 자동 등록에서 이미 본 게임. 여기 있는 게임은 목록에서 직접 지워도 다시 자동으로 추가하지 않습니다.");
            sb.AppendLine("AutoGamesSeen=" + string.Join(",", AutoGamesSeen));
            sb.AppendLine("# 기록 폴더(logs)를 며칠 동안 둘지. 더 오래된 감시 기록은 앱을 켤 때 지웁니다. 0이면 지우지 않음");
            sb.AppendLine("LogKeepDays=" + LogKeepDays);
            sb.AppendLine("# 1이면 하루에 한 번 GitHub에서 새 버전을 확인 (설치는 직접 누를 때만)");
            sb.AppendLine("UpdateCheck=" + (UpdateCheck ? "1" : "0"));
            sb.AppendLine("# 1이면 등록한 게임이 끝났을 때 그동안의 튐과 버벅임을 알림으로 정리 (게임 중에는 알리지 않음)");
            sb.AppendLine("GameReport=" + (GameReport ? "1" : "0"));
            // 원본에 바로 쓰면 먼저 비워지므로, 도중에 실패하면 빈 파일이 남는다. 임시 파일에 다 쓴 뒤 바꿔치기한다.
            string tmp = FilePath + ".tmp";
            try { File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(true)); }
            catch
            {
                try { File.Delete(tmp); }
                catch { }
                throw;
            }
            try
            {
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                else File.Move(tmp, FilePath);
            }
            catch
            {
                // 바꿔치기를 지원하지 않는 파일 시스템: 덮어쓰기로 물러난다. 이것도 안 되면 호출한 쪽이 오류를 보여 준다.
                try { File.Copy(tmp, FilePath, true); }
                finally
                {
                    try { File.Delete(tmp); }
                    catch { }
                }
            }
        }

        public static string[] ParseTargets(string s)
        {
            return s.Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        // 실행 파일 이름 목록. 이름에 공백이 있을 수 있어("League of Legends.exe") 쉼표와 세미콜론으로만 나눈다.
        // 경로에 쓸 수 없는 문자가 든 항목은 Path 함수가 예외를 던지므로 버리고, 전체 경로를 붙여 넣은 항목은 파일 이름만 남긴다.
        public static string[] ParseExeList(string s)
        {
            return s.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim().Trim('"'))
                .Where(x => x.Length > 0 && x.IndexOfAny(InvalidPathChars) < 0)
                .Select(x => Path.GetFileName(x).Trim())
                .Where(x => x.Length > 0)
                .Select(x => x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? x : x + ".exe")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        static bool IsOn(string v)
        {
            return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        static int Clamp(int v, int lo, int hi)
        {
            return Math.Max(lo, Math.Min(hi, v));
        }
    }
}
