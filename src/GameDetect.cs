using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace PingWatch
{
    // 지금 맨 앞에서 쓰고 있는 프로그램이 게임인지 가린다 (자동 게임 등록용).
    // 게임이 아닌 것이 등록되면 게임 모드가 그 프로그램을 제한에서 빼 주고 버벅임 기록이 엉뚱할 때 돌므로, 짐작으로는 넣지 않는다. 세 가지가 모두 맞아야 한다:
    //   1. 게임이라는 확실한 근거가 있는 폴더의 실행 파일이다 (GameName):
    //      알려진 게임의 실행 파일 이름 · Steam이 종류를 '게임'으로 적어 둔 앱 · Epic이 '게임'으로 분류한 설치
    //      · 안티치트 폴더 · 게임만 파는 곳의 표시 파일(GOG, Ubisoft, EA, Xbox, 배틀넷)
    //   2. 게임 본체다: 런처·편집기·서버 같은 이름이 아니고(NeverGame), 그 프로세스가 직접 화면을 그리고 있다
    //      (그래픽카드 3D를 쓰는 중이거나 Direct3D 전체 화면). 같은 폴더의 런처나 도구는 여기서 걸러진다.
    //   3. 지금 돌아가고 있다 (CPU를 쓰는 중).
    // 그래픽카드 사용량이나 게임 엔진 파일만으로는 넣지 않는다: 영상 플레이어, 3D 작업 도구, 엔진으로 만든 일반 프로그램도 똑같이 보인다.
    // 근거를 읽지 못하면 넣지 않는 쪽으로 끝난다. 프로세스의 메모리나 모듈은 읽지 않는다 (안티치트가 수상하게 본다).
    static class GameDetect
    {
        const double MinCores = 0.05;    // 지난 구간(약 30초)에 CPU 코어 하나의 5%는 써야 '돌아가는 중'으로 본다
        const double MinGpuPct = 3;      // 그 프로세스의 3D 사용률이 이 이상으로 이어져야 '화면을 그리는 중'으로 본다

        // 게임 폴더 안에 있어도 게임 본체가 아닌 것 (이름에 이 말이 들어 있으면 뺀다).
        // 게임에 딸려 오는 맵 편집기·모델 뷰어·설정 도구도 3D를 그려서 폴더와 그래픽카드 검사를 통과하므로 이름으로 막는다.
        static readonly Regex NotClient = new Regex(
            @"editor|tool|server|viewer|sdk|modkit|workshop|uploader|diagnos|" +
            @"(^|[^a-z])hammer|hlmv|faceposer|creationkit|modtool|launchpad|benchmark|config|setup",   // 'Warhammer'는 게임이다
            RegexOptions.IgnoreCase);

        // 여러 프로그램이 같이 쓰는 실행기. 이 이름을 등록하면 같은 실행기로 도는 게임 아닌 프로그램까지 게임으로 잡힌다.
        static readonly Regex SharedRuntime = new Regex(@"^(java|javaw|python|pythonw|py|node|nw|electron|dotnet|mono)$", RegexOptions.IgnoreCase);

        // 안티치트 폴더. 게임에만 딸려 온다.
        static readonly string[] AntiCheatDirs =
        {
            "EasyAntiCheat", "EasyAntiCheat_EOS", "BattlEye", "GameGuard", "XIGNCODE", "HShield", "BlackCipher", "AntiCheatExpert",
        };

        // 게임 폴더에만 있는 파일: 안티치트, 그리고 게임만 파는 곳이 남기는 표시 (배틀넷, EA, Ubisoft, Xbox).
        static readonly string[] GameMarks =
        {
            "start_protected_game.exe", "GameGuard.des", "BlackCipher.aes", "BlackCipher64.aes",
            ".build.info", @"__Installer\installerdata.xml",
            "uplay_r1_loader64.dll", "upc_r2_loader64.dll", "uplay_r164.dll", "upc_r1_loader64.dll",
            "MicrosoftGame.config",
        };

        static readonly string WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";

        // 여러 프로그램이 같이 쓰는 폴더. 여기에 놓인 표시는 어느 한 프로그램의 것이 아니라서 근거로 삼지 않는다
        // (예: Program Files (x86)\EasyAntiCheat는 안티치트 서비스가 깔리는 자리다).
        static readonly HashSet<string> SharedDirs = BuildSharedDirs();

        static HashSet<string> BuildSharedDirs()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folders = new[]
            {
                Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonProgramFilesX86,
                Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.Windows,
            };
            foreach (Environment.SpecialFolder f in folders)
            {
                try
                {
                    string p = Environment.GetFolderPath(f);
                    if (string.IsNullOrEmpty(p)) continue;
                    p = p.TrimEnd('\\');
                    set.Add(p);
                    if (f == Environment.SpecialFolder.LocalApplicationData) set.Add(p + @"\Programs");
                    if (f == Environment.SpecialFolder.UserProfile) set.Add(p + @"\Downloads");
                }
                catch { }
            }
            // 다른 관리자 계정으로 켜져 있으면 위의 사용자 폴더는 그 관리자의 것이다. 게임을 하는 계정의 폴더도 넣는다.
            try
            {
                string sid = Native.SessionUserSid();
                if (sid != null)
                {
                    try
                    {
                        using (Microsoft.Win32.RegistryKey k = Native.OpenUserKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders", false))
                        {
                            if (k != null)
                            {
                                foreach (string name in new[] { "Local AppData", "AppData", "Desktop", "Personal" })
                                {
                                    string p = k.GetValue(name) as string;
                                    if (string.IsNullOrEmpty(p)) continue;
                                    p = p.TrimEnd('\\');
                                    set.Add(p);
                                    if (name == "Local AppData") set.Add(p + @"\Programs");
                                }
                            }
                        }
                    }
                    catch { }
                    using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid))
                    {
                        string profile = k == null ? null : k.GetValue("ProfileImagePath") as string;
                        if (!string.IsNullOrEmpty(profile))
                        {
                            profile = Environment.ExpandEnvironmentVariables(profile).TrimEnd('\\');
                            set.Add(profile);
                            set.Add(profile + @"\Downloads");
                        }
                    }
                }
            }
            catch { }
            return set;
        }

        // 볼 필요도 없는 프로그램: 윈도우 자체, 런처·안티치트·보안 프로그램, 게임 본체가 아닌 exe(설치, 충돌 보고, 편집기, 서버 등),
        // 사용자가 '제한할 프로그램'·'뺄 프로그램'에 적어 둔 것. name은 확장자 없는 실행 파일 이름.
        public static bool NeverGame(string path, string name, Settings cfg)
        {
            if (path.StartsWith(WindowsDir, StringComparison.OrdinalIgnoreCase)) return true;
            if (GameScan.IsHelperExe(name) || GameMode.IsSystemOrLauncher(name) || NotBody(name)) return true;
            string exe = name + ".exe";
            return cfg.LimitApps.Contains(exe, StringComparer.OrdinalIgnoreCase) || cfg.NeverLimit.Contains(exe, StringComparer.OrdinalIgnoreCase);
        }

        // 게임 폴더에 있어도 게임 본체로 볼 수 없는 이름인지 (공용 실행기, 딸려 오는 도구). name은 확장자 없는 실행 파일 이름.
        public static bool NotBody(string name)
        {
            return SharedRuntime.IsMatch(name) || NotClient.IsMatch(name);
        }

        // 게임이면 등록할 때 보여 줄 이름, 아니면 null. 스레드 풀에서 부른다: 디스크와 레지스트리를 읽고,
        // 그래픽카드 사용량을 재는 데 3초쯤 걸린다. 예외를 내지 않는다.
        // cores: 지난 구간에 쓴 CPU (코어 수 단위, 모르면 음수). d3dFullScreen: Direct3D 전체 화면으로 돌고 있는지.
        public static string Judge(string path, int pid, double cores, bool d3dFullScreen)
        {
            try
            {
                if (cores < MinCores) return null;
                string game = GameName(path);
                if (game == null) return null;
                return d3dFullScreen || GpuBusy(pid) ? game : null;
            }
            catch { return null; }
        }

        // 그 실행 파일이 게임 폴더의 것이라고 확실히 말할 수 있으면 보여 줄 이름, 아니면 null.
        // 파일과 레지스트리만 읽는다. 예외를 내지 않는다.
        public static string GameName(string path)
        {
            try
            {
                // 어느 근거로도 등록되지 않게 이름부터 거른다.
                if (NotBody(Path.GetFileNameWithoutExtension(path))) return null;
                string known = GameScan.CatalogName(Path.GetFileName(path));
                if (known != null) return known;
                if (GameScan.InSteamLibrary(path))
                {
                    // Steam이 종류를 적어 둔 앱은 그것만 믿는다 (프로그램·도구로 적힌 앱은 여기서 끝).
                    bool typed;
                    string steam = GameScan.SteamGameAt(path, out typed);
                    if (typed) return steam;
                }
                string epic = GameScan.EpicGameAt(path);
                if (epic != null) return epic;
                if (HasGameMarks(path)) return DisplayName(path);
            }
            catch { }
            return null;
        }

        // 실행 파일이 놓인 폴더나 그 위쪽(게임 폴더의 맨 위)에 게임에만 있는 폴더·파일이 있는지.
        static bool HasGameMarks(string path)
        {
            string dir = Path.GetDirectoryName(path);
            for (int up = 0; up < 4 && dir != null && dir.Length > 3; up++)
            {
                dir = dir.TrimEnd('\\');
                DirectoryInfo parent = Directory.GetParent(dir);
                if (parent == null || SharedDirs.Contains(dir)) break;
                // 위로 올라갈 때는 드라이브 바로 아래 폴더(D:\Games 등)도 여러 게임이 같이 쓰는 자리로 본다.
                // 실행 파일이 놓인 폴더 자체는 드라이브 바로 아래여도 본다 (D:\게임이름에 깐 경우).
                if (up > 0 && parent.Parent == null) break;
                foreach (string d in AntiCheatDirs)
                {
                    if (Directory.Exists(Path.Combine(dir, d))) return true;
                }
                foreach (string f in GameMarks)
                {
                    if (File.Exists(Path.Combine(dir, f))) return true;
                }
                if (Directory.GetFiles(dir, "goggame-*.info").Length > 0) return true;   // GOG
                dir = parent.FullName;
            }
            return false;
        }

        // 그 프로세스가 그래픽카드의 3D 엔진을 계속 쓰고 있는지 (1.5초씩 두 번 모두 기준 이상).
        // 윈도우 10 1709부터 있는 'GPU Engine' 성능 카운터를 읽는다 (작업 관리자의 GPU 열과 같은 값). 못 읽으면 false.
        // 런처는 보통 화면을 다른 프로세스(브라우저 엔진)가 그려서 여기에 걸리지 않는다.
        static bool GpuBusy(int pid)
        {
            var counters = new List<PerformanceCounter>();
            try
            {
                var category = new PerformanceCounterCategory("GPU Engine");
                string prefix = "pid_" + pid + "_";
                foreach (string instance in category.GetInstanceNames())
                {
                    if (!instance.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (instance.IndexOf("engtype_3D", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    counters.Add(new PerformanceCounter("GPU Engine", "Utilization Percentage", instance, true));
                }
                if (counters.Count == 0) return false;
                foreach (PerformanceCounter c in counters) c.NextValue();   // 첫 값은 기준만 잡는다
                for (int round = 0; round < 2; round++)
                {
                    Thread.Sleep(1500);
                    double sum = 0;
                    foreach (PerformanceCounter c in counters) sum += c.NextValue();
                    if (sum < MinGpuPct) return false;
                }
                return true;
            }
            catch { return false; }   // 카운터가 없는 윈도우, 그 사이 끝난 프로세스
            finally
            {
                foreach (PerformanceCounter c in counters)
                {
                    try { c.Dispose(); }
                    catch { }
                }
            }
        }

        // 화면과 알림에 보일 이름: 실행 파일에 적힌 설명 → 제품 이름 → 파일 이름.
        static string DisplayName(string path)
        {
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                if (!string.IsNullOrWhiteSpace(info.FileDescription)) return info.FileDescription.Trim();
                if (!string.IsNullOrWhiteSpace(info.ProductName)) return info.ProductName.Trim();
            }
            catch { }
            return Path.GetFileNameWithoutExtension(path);
        }
    }
}
