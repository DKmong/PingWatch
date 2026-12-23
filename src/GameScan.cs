using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PingWatch
{
    sealed class FoundGame
    {
        public string Name;
        public string[] Exes;    // 게임이 실행 중일 때 보이는 실행 파일 이름 (경로 없이)
        public string Source;    // 어디서 찾았는지 (Steam, Epic, 라이엇, 설치 목록, 윈도우 게임 목록)
        public bool Exact;       // false면 폴더 안의 exe를 짐작한 것 (확인 필요)
    }

    // 이 PC의 게임 찾기. 파일, 레지스트리, 실행 중인 프로그램 목록을 읽기만 하고 아무것도 실행하거나 바꾸지 않는다.
    // Run의 결과는 사용자가 체크해서 고른다: 잘못 잡힌 항목(예: 늘 켜져 있는 Wallpaper Engine)이
    // 게임 목록에 들어가면 게임 모드가 그 프로그램을 제한에서 빼 주고 버벅임 기록이 내내 돌기 때문.
    // 자동 등록은 게임이라고 확실히 말할 수 있는 것만 쓴다: RunKnown(아래 Catalog의 게임)과 GameDetect
    // (Steam·Epic이 '게임'으로 분류한 폴더인지는 여기 SteamGameAt·EpicGameAt이 알려 준다).
    static class GameScan
    {
        sealed class Known
        {
            public string Name;
            public string[] Exes;
            public string RiotProduct;   // ProgramData\Riot Games\Metadata 아래 폴더 이름
            public string[] Keywords;    // 설치 목록/Steam/Epic 이름에 이 글자가 들어 있으면 이 게임
        }

        static Known K(string name, string[] exes, string riot, params string[] keywords)
        {
            var k = new Known();
            k.Name = name;
            k.Exes = exes;
            k.RiotProduct = riot;
            k.Keywords = keywords;
            return k;
        }

        // 많이 하는 게임의 '플레이 중' 실행 파일 이름. 런처 이름이 아니라 게임 본체 이름이어야 한다.
        // 더 구체적인 이름을 먼저 둔다 (StarCraft II가 StarCraft보다 앞).
        static readonly Known[] Catalog =
        {
            K("리그 오브 레전드", new[] { "League of Legends.exe" }, "league_of_legends.live", "League of Legends", "리그 오브 레전드"),
            K("발로란트", new[] { "VALORANT-Win64-Shipping.exe" }, "valorant.live", "VALORANT", "발로란트"),
            K("배틀그라운드", new[] { "TslGame.exe" }, null, "PUBG", "BATTLEGROUNDS", "배틀그라운드"),
            K("오버워치 2", new[] { "Overwatch.exe" }, null, "Overwatch", "오버워치"),
            K("로스트아크", new[] { "LOSTARK.exe" }, null, "Lost Ark", "LOST ARK", "로스트아크"),
            K("메이플스토리", new[] { "MapleStory.exe" }, null, "MapleStory", "메이플스토리"),
            K("던전앤파이터", new[] { "DNF.exe" }, null, "던전앤파이터", "Dungeon Fighter", "Dungeon & Fighter"),
            K("서든어택", new[] { "SuddenAttack.exe" }, null, "Sudden Attack", "SuddenAttack", "서든어택"),
            K("카운터 스트라이크 2", new[] { "cs2.exe" }, null, "Counter-Strike 2"),
            K("도타 2", new[] { "dota2.exe" }, null, "Dota 2"),
            K("에이펙스 레전드", new[] { "r5apex.exe", "r5apex_dx12.exe" }, null, "Apex Legends"),
            K("레인보우 식스 시즈", new[] { "RainbowSix.exe" }, null, "Rainbow Six Siege", "레인보우 식스"),
            K("포트나이트", new[] { "FortniteClient-Win64-Shipping.exe" }, null, "Fortnite", "포트나이트"),
            K("스타크래프트 II", new[] { "SC2_x64.exe" }, null, "StarCraft II", "스타크래프트 II"),
            K("스타크래프트", new[] { "StarCraft.exe" }, null, "StarCraft", "스타크래프트"),
            K("디아블로 IV", new[] { "Diablo IV.exe" }, null, "Diablo IV", "디아블로 IV"),
            K("하스스톤", new[] { "Hearthstone.exe" }, null, "Hearthstone", "하스스톤"),
            K("월드 오브 워크래프트", new[] { "Wow.exe" }, null, "World of Warcraft", "월드 오브 워크래프트"),
            K("로블록스", new[] { "RobloxPlayerBeta.exe" }, null, "Roblox Player"),
            K("패스 오브 엑자일", new[] { "PathOfExile.exe", "PathOfExile_x64.exe", "PathOfExileSteam.exe", "PathOfExile_x64Steam.exe" }, null, "Path of Exile"),
            K("워프레임", new[] { "Warframe.x64.exe" }, null, "Warframe"),
            K("파이널 판타지 XIV", new[] { "ffxiv_dx11.exe" }, null, "FINAL FANTASY XIV"),
            K("osu!", new[] { "osu!.exe" }, null, "osu!"),
            K("원신", new[] { "GenshinImpact.exe", "YuanShen.exe" }, null, "Genshin Impact"),
            K("붕괴: 스타레일", new[] { "StarRail.exe" }, null, "Honkai: Star Rail"),
            K("젠레스 존 제로", new[] { "ZenlessZoneZero.exe" }, null, "Zenless Zone Zero"),
        };

        // Steam에 '앱'으로 설치되지만 게임이 아니거나 늘 켜져 있는 것들
        static readonly Regex SteamNotGame = new Regex(
            @"Steamworks|Redistributable|Wallpaper Engine|SteamVR|Proton|Steam Linux Runtime|Soundtrack|Dedicated Server|\bSDK\b|Spacewar|" +
            @"Soundpad|Lossless Scaling|VTube Studio|Borderless Gaming|Voicemod|OBS Studio|Virtual Desktop",
            RegexOptions.IgnoreCase);

        // 게임 폴더 안에서 게임 본체가 아닌 exe
        static readonly Regex NotGameExe = new Regex(
            @"unins|uninstall|setup|install|redist|vc_?redist|dxsetup|directx|crash|report|launcher|helper|update|patch|config|settings|" +
            @"benchmark|easyanticheat|battleye|beservice|unitycrashhandler|cefprocess|webhelper|dotnet|prereq|oalinst|physx|vrmonitor",
            RegexOptions.IgnoreCase);

        static readonly Regex SkipDir = new Regex(@"^(_?CommonRedist|Redist|redist|Support|Prerequisites|DirectX|__Installer|Extras)$", RegexOptions.IgnoreCase);

        // 게임 본체가 아닌 exe 이름인지 (런처, 설치, 충돌 보고 등). 확장자 없이.
        public static bool IsHelperExe(string name)
        {
            return NotGameExe.IsMatch(name);
        }

        // Catalog에 있는 게임의 실행 파일이면 그 게임 이름, 아니면 null.
        public static string CatalogName(string exe)
        {
            foreach (Known k in Catalog)
            {
                if (k.Exes.Contains(exe, StringComparer.OrdinalIgnoreCase)) return k.Name;
            }
            return null;
        }

        // 화면에 보일 게임 이름. Catalog에 없으면 실행 파일 이름.
        public static string Title(string exe)
        {
            return CatalogName(exe) ?? Path.GetFileNameWithoutExtension(exe);
        }

        public static List<FoundGame> Run()
        {
            return Scan(false);
        }

        // Catalog에 있는 게임 중 설치된 것만. 게임 폴더를 뒤지지 않아서 빠르다.
        public static List<FoundGame> RunKnown()
        {
            return Scan(true);
        }

        static List<FoundGame> Scan(bool knownOnly)
        {
            var found = new List<FoundGame>();
            // 지금 창이 떠 있는 프로그램들의 실행 파일 경로. 고르는 화면에서만 쓴다.
            List<string> running = knownOnly ? new List<string>() : RunningPaths();
            Try(() => ScanRiot(found));
            Try(() => ScanSteam(found, knownOnly, running));
            Try(() => ScanEpic(found, knownOnly));
            Try(() => ScanUninstall(found));
            Try(() => ScanWindowsGameList(found, knownOnly));
            Try(() => ScanRunning(found, running));
            return Merge(found);
        }

        static void Try(Action a)
        {
            try { a(); }
            catch { }   // 한 곳을 못 읽어도 나머지는 계속
        }

        static Known Match(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            foreach (Known k in Catalog)
                foreach (string kw in k.Keywords)
                    if (name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) return k;
            return null;
        }

        static void Add(List<FoundGame> list, string name, string[] exes, string source, bool exact)
        {
            var g = new FoundGame();
            g.Name = name;
            g.Exes = exes;
            g.Source = source;
            g.Exact = exact;
            list.Add(g);
        }

        static string CommonData
        {
            get { return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData); }
        }

        // ---------- 라이엇: ProgramData\Riot Games\Metadata\<제품>.live 폴더가 있으면 설치된 것 ----------
        static void ScanRiot(List<FoundGame> list)
        {
            string meta = Path.Combine(CommonData, @"Riot Games\Metadata");
            if (!Directory.Exists(meta)) return;
            foreach (Known k in Catalog)
            {
                if (k.RiotProduct != null && Directory.Exists(Path.Combine(meta, k.RiotProduct)))
                    Add(list, k.Name, k.Exes, "라이엇", true);
            }
        }

        // ---------- Steam: 라이브러리 폴더들 → 각 라이브러리의 appmanifest_*.acf ----------
        // 드라이브마다 Steam 라이브러리가 흔히 놓이는 자리. Steam을 다시 깔았거나 옮겨서 Steam 기록에 없는 라이브러리를 찾는다.
        static readonly string[] SteamDirNames =
        {
            "SteamLibrary", "Steam", @"Program Files (x86)\Steam", @"Program Files\Steam", @"Games\Steam", @"Games\SteamLibrary",
        };

        const string SteamCommon = @"\steamapps\common\";

        // Steam이 설치된 폴더 (없으면 null).
        static string SteamRoot()
        {
            string steam = UserRegString(@"Software\Valve\Steam", "SteamPath")
                           ?? RegString(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
            return steam == null ? null : steam.Replace('/', '\\');
        }

        // steamapps 폴더가 들어 있는 폴더들: 레지스트리의 설치 위치, libraryfolders.vdf에 적힌 라이브러리, 드라이브별 흔한 자리.
        static List<string> SteamLibraries()
        {
            var libs = new List<string>();
            string steam = SteamRoot();
            if (steam != null)
            {
                libs.Add(steam);
                try
                {
                    string lf = Path.Combine(steam, @"steamapps\libraryfolders.vdf");
                    if (File.Exists(lf))
                    {
                        string text = File.ReadAllText(lf);
                        // 새 형식: "path" "D:\\SteamLibrary" / 옛 형식: "1" "D:\\SteamLibrary"
                        foreach (Match m in Regex.Matches(text, "\"(?:path|\\d+)\"\\s+\"([A-Za-z]:[^\"]*)\""))
                            libs.Add(m.Groups[1].Value.Replace("\\\\", "\\"));
                    }
                }
                catch { }
            }
            try
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    if (d.DriveType != DriveType.Fixed) continue;
                    foreach (string sub in SteamDirNames) libs.Add(Path.Combine(d.Name, sub));
                }
            }
            catch { }
            // 끝의 '\'만 다른 같은 폴더를 하나로 (드라이브 루트 "D:\"는 그대로 둔다).
            return libs.Select(l => l.Length > 3 ? l.TrimEnd('\\') : l)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(l => Directory.Exists(Path.Combine(l, "steamapps")))
                .ToList();
        }

        static void ScanSteam(List<FoundGame> list, bool knownOnly, List<string> running)
        {
            // 설치된 앱을 먼저 모으고, Steam이 적어 둔 종류를 한 번에 읽는다.
            var installed = new List<string[]>();   // [앱 번호, 이름, 설치 폴더 이름, steamapps 경로]
            foreach (string lib in SteamLibraries())
            {
                string apps = Path.Combine(lib, "steamapps");
                string[] files;
                try { files = Directory.GetFiles(apps, "appmanifest_*.acf"); }
                catch { continue; }
                foreach (string acf in files)
                {
                    string t;
                    try { t = File.ReadAllText(acf); }
                    catch { continue; }
                    string name = Field(t, "name"), dir = Field(t, "installdir");
                    if (name == null || dir == null || SteamNotGame.IsMatch(name)) continue;
                    installed.Add(new[] { Field(t, "appid") ?? "", name, dir, apps });
                }
            }
            Dictionary<int, string> types = SteamTypes(installed.Select(a => AppId(a[0])).Where(id => id > 0).Distinct().ToList());
            foreach (string[] a in installed)
            {
                // 종류가 게임이 아니라고 적힌 앱(프로그램, 도구, 음악 등)은 뺀다.
                // 종류를 읽지 못한 앱은 이름으로만 걸러서 보여 준다: 이 목록은 사용자가 보고 고른다.
                string type;
                if (types.TryGetValue(AppId(a[0]), out type) && !IsGameType(type)) continue;
                string name = a[1], dir = a[2], apps = a[3];
                Known k = Match(name);
                if (k != null)
                {
                    Add(list, k.Name, k.Exes, "Steam", true);
                    continue;
                }
                if (knownOnly) continue;
                string gameDir = Path.Combine(apps, "common", dir);
                // 지금 켜져 있는 게임이면 짐작하지 않고 그 실행 파일을 쓴다.
                string live = running.FirstOrDefault(p => p.StartsWith(gameDir + "\\", StringComparison.OrdinalIgnoreCase));
                if (live != null)
                {
                    Add(list, name, new[] { Path.GetFileName(live) }, "Steam", true);
                    continue;
                }
                string exe = GuessExe(gameDir, name, dir);
                if (exe != null) Add(list, name, new[] { exe }, "Steam", false);
            }
        }

        static int AppId(string s)
        {
            int id;
            return int.TryParse(s, out id) ? id : 0;
        }

        // 실행 파일이 Steam 라이브러리의 게임 폴더(...\steamapps\common\<게임>\) 안에 있는지. 경로 글자만 본다.
        public static bool InSteamLibrary(string exePath)
        {
            return exePath.IndexOf(SteamCommon, StringComparison.OrdinalIgnoreCase) > 0;
        }

        // 그 실행 파일이 Steam 게임의 것이면 게임 이름, 아니면 null. 자동 등록이 쓴다.
        // 게임인지는 Steam이 적어 둔 앱 종류로만 정한다. typed가 false면 종류를 읽지 못한 것이고(결과는 null),
        // typed가 true인데 null이면 게임이 아닌 앱(프로그램, 도구 등)이거나 게임 본체가 아닌 exe다.
        // 경로에서 라이브러리를 알아내므로 Steam 기록에 없는 라이브러리나 앱을 켠 뒤에 깐 게임도 잡힌다. 예외를 내지 않는다.
        public static string SteamGameAt(string exePath, out bool typed)
        {
            typed = false;
            try
            {
                int at = exePath.IndexOf(SteamCommon, StringComparison.OrdinalIgnoreCase);
                if (at <= 0) return null;
                int start = at + SteamCommon.Length;
                int end = exePath.IndexOf('\\', start);
                if (end <= start) return null;   // common 바로 아래에 놓인 파일
                string dir = exePath.Substring(start, end - start);
                string apps = exePath.Substring(0, at) + @"\steamapps";
                string name = null;
                int appid = 0;
                int owners = 0;   // 이 폴더를 설치 폴더로 적어 둔 앱 수
                foreach (string acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
                {
                    string t;
                    try { t = File.ReadAllText(acf); }
                    catch { continue; }
                    string installed = Field(t, "installdir");
                    if (installed == null || !string.Equals(installed, dir, StringComparison.OrdinalIgnoreCase)) continue;
                    owners++;
                    name = Field(t, "name");
                    appid = AppId(Field(t, "appid"));
                }
                // 도구 앱이 게임 폴더에 같이 깔리기도 한다. 여러 앱이 같은 폴더를 쓰면 exe가 어느 앱 것인지 알 수 없으니 넣지 않는다.
                if (owners > 1)
                {
                    typed = true;
                    return null;
                }
                if (name == null || appid <= 0) return null;   // Steam 기록이 없는 폴더: 무슨 앱인지 알 수 없다
                if (NotGameExe.IsMatch(Path.GetFileNameWithoutExtension(exePath)) || SteamNotGame.IsMatch(name))
                {
                    typed = true;
                    return null;
                }
                string type;
                if (!SteamTypes(new[] { appid }).TryGetValue(appid, out type)) return null;
                typed = true;
                return IsGameType(type) ? name : null;
            }
            catch { return null; }
        }

        // ---------- Steam 앱 종류: 게임인지, 프로그램·도구·음악 같은 다른 것인지 ----------
        // Steam이 설치 폴더의 appcache\appinfo.vdf에 앱마다 적어 둔 종류("Game", "Application", "Tool", "Demo" ...)를 읽는다.
        // 파일 구조: 머리(매직 4바이트, 유니버스 4바이트, v29부터 문자열 표 위치 8바이트) 뒤에
        // [앱 번호 4, 크기 4, 그 크기만큼의 내용]이 앱 번호 0이 나올 때까지 이어진다. 내용 안의 "type" 문자열 값이 종류다.
        // v27·v28은 키 이름이 글자로 들어 있고, v29(2024년 6월)부터는 파일 끝 문자열 표의 번호로 들어 있다.
        // 구조가 예상과 다르면 읽은 데까지만 돌려준다: 종류를 모르는 앱은 게임으로 치지 않으므로 틀려도 잘못 등록되지는 않는다.
        static readonly HashSet<string> SteamAppTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "game", "application", "tool", "demo", "dlc", "config", "music", "video", "beta", "hardware", "mod", "guide",
            "driver", "media", "series", "episode", "plugin", "advertising",
        };

        // 데모도 게임이다. 나머지 종류는 게임 본체가 아니다.
        static bool IsGameType(string type)
        {
            return string.Equals(type, "game", StringComparison.OrdinalIgnoreCase) || string.Equals(type, "demo", StringComparison.OrdinalIgnoreCase);
        }

        // 앱 번호 -> 종류. 읽지 못한 앱은 들어 있지 않다. 예외를 내지 않는다.
        static Dictionary<int, string> SteamTypes(ICollection<int> wanted)
        {
            var types = new Dictionary<int, string>();
            try
            {
                string steam = SteamRoot();
                if (steam == null || wanted.Count == 0) return types;
                string file = Path.Combine(steam, @"appcache\appinfo.vdf");
                if (!File.Exists(file)) return types;
                // Steam이 켜져 있으면 이 파일을 열어 두고 있어서 같이 읽을 수 있게 연다.
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
                {
                    var head = new byte[16];
                    if (ReadFull(fs, head, 0, 8) != 8) return types;
                    uint magic = BitConverter.ToUInt32(head, 0);
                    int version = (int)(magic & 0xFF);
                    if ((magic & 0xFFFFFF00) != 0x07564400 || version < 0x27) return types;   // 모르는 파일

                    byte[] typeKey;   // 내용에서 찾을 바이트: 문자열 값 표시(1) 다음에 "type" 키
                    long first = 8;   // 첫 앱이 시작하는 자리
                    if (version >= 0x29)
                    {
                        if (ReadFull(fs, head, 8, 8) != 8) return types;
                        int index = StringTableIndex(fs, BitConverter.ToInt64(head, 8), "type");
                        if (index < 0) return types;
                        typeKey = new byte[5];
                        typeKey[0] = 1;
                        BitConverter.GetBytes(index).CopyTo(typeKey, 1);
                        first = 16;
                    }
                    else typeKey = new byte[] { 1, (byte)'t', (byte)'y', (byte)'p', (byte)'e', 0 };

                    fs.Position = first;
                    var entry = new byte[8];
                    for (int n = 0; n < 1000000 && types.Count < wanted.Count; n++)
                    {
                        if (ReadFull(fs, entry, 0, 8) != 8) break;
                        int appid = BitConverter.ToInt32(entry, 0);
                        long size = BitConverter.ToUInt32(entry, 4);
                        if (appid == 0) break;
                        long next = fs.Position + size;
                        if (size < 40 || next > fs.Length) break;   // 구조가 예상과 다르다
                        if (wanted.Contains(appid) && size <= 16 * 1024 * 1024)
                        {
                            var data = new byte[size];
                            if (ReadFull(fs, data, 0, (int)size) != size) break;
                            string type = FindAppType(data, typeKey);
                            if (type != null) types[appid] = type;
                        }
                        fs.Position = next;
                    }
                }
            }
            catch { }
            return types;
        }

        // 문자열 표(개수 4바이트 뒤에 0으로 끝나는 문자열들)에서 key가 몇 번째인지. 없거나 이상하면 -1.
        static int StringTableIndex(FileStream fs, long offset, string key)
        {
            long length = fs.Length - offset;
            if (offset < 16 || length < 8 || length > 64 * 1024 * 1024) return -1;
            fs.Position = offset;
            var table = new byte[length];
            if (ReadFull(fs, table, 0, (int)length) != length) return -1;
            int count = BitConverter.ToInt32(table, 0);
            if (count <= 0) return -1;
            byte[] want = Encoding.ASCII.GetBytes(key);
            int pos = 4;
            for (int i = 0; i < count && pos < table.Length; i++)
            {
                int end = Array.IndexOf(table, (byte)0, pos);
                if (end < 0) return -1;
                if (end - pos == want.Length && BytesAt(table, pos, want)) return i;
                pos = end + 1;
            }
            return -1;
        }

        // 앱 내용에서 "type" 키의 값 가운데 앱 종류로 쓰이는 낱말이 처음 나오는 것.
        // (다른 자리의 "type"에는 "developer", "default" 같은 값이 오므로 종류 낱말만 받는다.)
        static string FindAppType(byte[] data, byte[] typeKey)
        {
            for (int i = 40; i + typeKey.Length < data.Length; i++)   // 앞 40바이트는 해시 같은 머리 정보
            {
                if (data[i] != typeKey[0] || !BytesAt(data, i, typeKey)) continue;
                int start = i + typeKey.Length, end = start;
                while (end < data.Length && end - start <= 16 && data[end] != 0) end++;
                if (end >= data.Length || data[end] != 0 || end == start) continue;
                string value = Encoding.ASCII.GetString(data, start, end - start);
                if (SteamAppTypes.Contains(value)) return value;
            }
            return null;
        }

        static bool BytesAt(byte[] data, int at, byte[] want)
        {
            if (at < 0 || at + want.Length > data.Length) return false;
            for (int i = 0; i < want.Length; i++)
            {
                if (data[at + i] != want[i]) return false;
            }
            return true;
        }

        static int ReadFull(Stream s, byte[] buffer, int offset, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Read(buffer, offset + got, count - got);
                if (n <= 0) break;
                got += n;
            }
            return got;
        }

        // ---------- 지금 켜져 있는 게임 (창이 떠 있는 프로그램 가운데 게임으로 확인되는 것). 정확한 실행 파일 이름을 알 수 있다 ----------
        // 윈도우 자체와 이 앱, 게임 본체가 아닌 exe(런처, 설치 등)는 먼저 뺀다.
        static List<string> RunningPaths()
        {
            var paths = new List<string>();
            try
            {
                string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
                int self = Process.GetCurrentProcess().Id;
                foreach (int pid in Native.WindowedProcesses())
                {
                    if (pid == self) continue;
                    string p = Native.ProcessPath(pid);
                    if (p == null || p.StartsWith(windows, StringComparison.OrdinalIgnoreCase)) continue;
                    string name = Path.GetFileNameWithoutExtension(p);
                    if (NotGameExe.IsMatch(name) || GameMode.IsSystemOrLauncher(name) || GameDetect.NotBody(name)) continue;
                    if (!paths.Contains(p, StringComparer.OrdinalIgnoreCase)) paths.Add(p);
                }
            }
            catch { }
            return paths;
        }

        // 게임이라는 확실한 근거가 있는 것만 넣는다 (GameDetect.GameName). 브라우저 같은 다른 프로그램은 목록에 올리지 않는다.
        static void ScanRunning(List<FoundGame> list, List<string> running)
        {
            foreach (string path in running)
            {
                string exe = Path.GetFileName(path);
                Known k = Catalog.FirstOrDefault(c => c.Exes.Contains(exe, StringComparer.OrdinalIgnoreCase));
                if (k != null)
                {
                    Add(list, k.Name, k.Exes, "실행 중", true);
                    continue;
                }
                string name = GameDetect.GameName(path);
                if (name != null) Add(list, name, new[] { exe }, "실행 중", true);
            }
        }

        static string Field(string acf, string key)
        {
            Match m = Regex.Match(acf, "\"" + key + "\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Replace("\\\\", "\\") : null;
        }

        // 게임 폴더에서 본체 exe 짐작: 런처/설치/충돌 보고 같은 걸 빼고, 이름이 게임 이름과 닮았거나
        // 언리얼 엔진 본체(-Shipping)거나 Binaries\Win64 안에 있으면 점수를 더 준다. 같으면 큰 파일.
        static string GuessExe(string root, string name, string dir)
        {
            if (!Directory.Exists(root)) return null;
            var tokens = new[] { Norm(name), Norm(dir) }.Where(t => t.Length >= 3).ToArray();
            string best = null;
            int bestScore = int.MinValue;
            long bestSize = -1;
            int seen = 0;
            foreach (string f in Exes(root, 0))
            {
                if (++seen > 3000) break;   // 아주 큰 폴더에서 오래 걸리지 않게
                string fn = Path.GetFileNameWithoutExtension(f);
                if (NotGameExe.IsMatch(fn) || GameDetect.NotBody(fn)) continue;
                string n = Norm(fn);
                int score = 0;
                // 짧은 이름(예: "x")이 아무 데나 겹치지 않게 3글자 이상일 때만 비교한다.
                if (n.Length >= 3 && tokens.Any(t => n.Contains(t) || t.Contains(n))) score += 3;
                if (fn.IndexOf("shipping", StringComparison.OrdinalIgnoreCase) >= 0) score += 2;
                if (f.IndexOf(@"\Binaries\Win64\", StringComparison.OrdinalIgnoreCase) >= 0) score += 1;
                long size;
                try { size = new FileInfo(f).Length; }
                catch { continue; }
                if (score > bestScore || (score == bestScore && size > bestSize))
                {
                    best = Path.GetFileName(f);
                    bestScore = score;
                    bestSize = size;
                }
            }
            return best;
        }

        static IEnumerable<string> Exes(string dir, int depth)
        {
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(dir, "*.exe");
                dirs = depth < 3 ? Directory.GetDirectories(dir) : new string[0];
            }
            catch { yield break; }
            foreach (string f in files) yield return f;
            foreach (string d in dirs)
            {
                if (SkipDir.IsMatch(Path.GetFileName(d))) continue;
                foreach (string f in Exes(d, depth + 1)) yield return f;
            }
        }

        static string Norm(string s)
        {
            return new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        }

        // ---------- Epic: ProgramData\Epic\EpicGamesLauncher\Data\Manifests\*.item (JSON) ----------
        static void ScanEpic(List<FoundGame> list, bool knownOnly)
        {
            string dir = Path.Combine(CommonData, @"Epic\EpicGamesLauncher\Data\Manifests");
            if (!Directory.Exists(dir)) return;
            foreach (string item in Directory.GetFiles(dir, "*.item"))
            {
                string t;
                try { t = File.ReadAllText(item); }
                catch { continue; }
                Match cats = Regex.Match(t, "\"AppCategories\"\\s*:\\s*\\[([^\\]]*)\\]");
                if (cats.Success && cats.Groups[1].Value.IndexOf("\"games\"", StringComparison.OrdinalIgnoreCase) < 0) continue;
                string name = JsonString(t, "DisplayName");
                string launch = JsonString(t, "LaunchExecutable");
                if (name == null) continue;
                Known k = Match(name);
                if (k != null)
                {
                    Add(list, k.Name, k.Exes, "Epic", true);
                    continue;
                }
                if (knownOnly || string.IsNullOrEmpty(launch)) continue;
                string exe = Path.GetFileName(launch.Replace('/', '\\'));
                // 공용 실행기나 딸려 오는 도구가 적힌 기록은 게임 본체가 아니라서 넣지 않는다.
                if (GameDetect.NotBody(Path.GetFileNameWithoutExtension(exe))) continue;
                // 이 칸에 런처가 적힌 게임도 있어서(실제 게임은 그 런처가 따로 띄움) 그때는 '추정'으로 둔다.
                Add(list, name, new[] { exe }, "Epic", exe.IndexOf("launcher", StringComparison.OrdinalIgnoreCase) < 0);
            }
        }

        // 그 실행 파일이 Epic이 '게임'으로 분류해 설치한 폴더 안에 있으면 게임 이름, 아니면 null. 예외를 내지 않는다.
        // 같은 폴더를 쓰는 추가 콘텐츠 기록도 있어서, 게임으로 분류된 기록이 나올 때까지 본다.
        public static string EpicGameAt(string exePath)
        {
            try
            {
                string dir = Path.Combine(CommonData, @"Epic\EpicGamesLauncher\Data\Manifests");
                if (!Directory.Exists(dir)) return null;
                foreach (string item in Directory.GetFiles(dir, "*.item"))
                {
                    string t;
                    try { t = File.ReadAllText(item); }
                    catch { continue; }
                    string root = JsonString(t, "InstallLocation");
                    if (string.IsNullOrEmpty(root)) continue;
                    root = root.Replace('/', '\\').TrimEnd('\\') + "\\";
                    if (root.Length <= 3 || !exePath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    Match cats = Regex.Match(t, "\"AppCategories\"\\s*:\\s*\\[([^\\]]*)\\]");
                    if (!cats.Success || cats.Groups[1].Value.IndexOf("\"games\"", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    return JsonString(t, "DisplayName") ?? Path.GetFileName(root.TrimEnd('\\'));
                }
            }
            catch { }
            return null;
        }

        static string JsonString(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!m.Success) return null;
            try { return Regex.Unescape(m.Groups[1].Value); }
            catch { return m.Groups[1].Value; }
        }

        // ---------- 프로그램 설치 목록 (제어판 '프로그램 제거'와 같은 곳): 이름으로 알려진 게임만 ----------
        // 배틀넷, 넥슨, 스마일게이트처럼 기록 형식이 제각각인 런처의 게임을 여기서 잡는다.
        static void ScanUninstall(List<FoundGame> list)
        {
            const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
            var opened = new List<RegistryKey>();
            try
            {
                foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    try { opened.Add(RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view)); }
                    catch { }
                }
                foreach (RegistryKey root in opened)
                {
                    using (RegistryKey un = root.OpenSubKey(path))
                    {
                        ScanUninstallKey(un, list);
                    }
                }
                // 사용자별 목록은 세션에 로그온한 계정의 것을 본다.
                using (RegistryKey un = Native.OpenUserKey(path, false))
                {
                    ScanUninstallKey(un, list);
                }
            }
            finally
            {
                foreach (RegistryKey k in opened)
                {
                    try { k.Dispose(); }
                    catch { }
                }
            }
        }

        static void ScanUninstallKey(RegistryKey un, List<FoundGame> list)
        {
            if (un == null) return;
            foreach (string sub in un.GetSubKeyNames())
            {
                string name = RegString(un, sub, "DisplayName");
                Known k = Match(name);
                if (k != null) Add(list, k.Name, k.Exes, "설치 목록", true);
            }
        }

        // ---------- 윈도우 게임 목록 (Xbox Game Bar가 인식한 게임) ----------
        // 대부분은 실행 파일 정보 없이 암호화된 경로만 있어서, 실행 파일 경로가 그대로 적힌 항목만 쓴다.
        static void ScanWindowsGameList(List<FoundGame> list, bool knownOnly)
        {
            using (RegistryKey ch = Native.OpenUserKey(@"System\GameConfigStore\Children", false))
            {
                if (ch == null) return;
                foreach (string sub in ch.GetSubKeyNames())
                {
                    string full = RegString(ch, sub, "MatchedExeFullPath");
                    if (string.IsNullOrEmpty(full)) continue;
                    string exe = Path.GetFileName(full);
                    Known k = Match(exe) ?? Match(Path.GetFileName(Path.GetDirectoryName(full) ?? ""));
                    if (k != null) Add(list, k.Name, k.Exes, "윈도우 게임 목록", true);
                    else if (!knownOnly) Add(list, Path.GetFileName(Path.GetDirectoryName(full) ?? exe), new[] { exe }, "윈도우 게임 목록", true);
                }
            }
        }

        static string RegString(RegistryKey root, string sub, string value)
        {
            try
            {
                using (RegistryKey k = root.OpenSubKey(sub))
                {
                    return k == null ? null : k.GetValue(value) as string;
                }
            }
            catch { return null; }
        }

        // 세션에 로그온한 계정의 HKCU에서 읽는다.
        static string UserRegString(string sub, string value)
        {
            try
            {
                using (RegistryKey k = Native.OpenUserKey(sub, false))
                {
                    return k == null ? null : k.GetValue(value) as string;
                }
            }
            catch { return null; }
        }

        // 같은 게임이 여러 곳에서 잡히면 하나로. 확실한 것(Exact)을 남기고 출처는 모아서 보여 준다.
        static List<FoundGame> Merge(List<FoundGame> found)
        {
            var result = new List<FoundGame>();
            foreach (var grp in found.GroupBy(g => g.Exes[0], StringComparer.OrdinalIgnoreCase))
            {
                FoundGame best = grp.OrderByDescending(g => g.Exact).First();
                var g2 = new FoundGame();
                g2.Name = best.Name;
                g2.Exes = best.Exes;
                g2.Exact = best.Exact;
                g2.Source = string.Join(" · ", grp.Select(g => g.Source).Distinct());
                result.Add(g2);
            }
            return result.OrderBy(g => g.Exact ? 0 : 1).ThenBy(g => g.Name, StringComparer.CurrentCulture).ToList();
        }
    }
}
