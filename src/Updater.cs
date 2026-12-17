using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PingWatch
{
    // 새 버전 한 건: GitHub 릴리스에 올라온 실행 파일.
    sealed class UpdateInfo
    {
        public string Version;    // 릴리스 태그에서 v를 뗀 값 (예: 1.0.1)
        public string AssetUrl;   // 실행 파일을 내려받는 API 주소
        public long Size;
        public string Sha256;     // GitHub가 계산해 둔 값 (없으면 null)
    }

    // GitHub 릴리스에서 새 버전을 찾아 실행 파일을 바꾼다.
    // 초안이 아닌 릴리스 가운데 버전이 가장 높은 것을 본다 (사전 릴리스 포함).
    // 저장소가 공개라 로그인 없이 읽는다. 로그인하지 않은 요청은 GitHub가 IP마다 시간당 횟수를 제한하지만 하루 한 번 확인에는 넉넉하다.
    // 네트워크를 기다리므로 스레드 풀에서 부른다. 실패는 사용자에게 보여 줄 말을 담은 예외로 알린다.
    static class Updater
    {
        const string Repo = "DKmong/PingWatch";
        const string AssetName = "PingWatch.exe";
        const string ApiRoot = "https://api.github.com/";
        const long MaxSize = 64L * 1024 * 1024;   // 실행 파일은 수백 KB다. 터무니없이 큰 파일은 받지 않는다
        const int TimeoutMs = 15000;

        // 지금 버전보다 새 릴리스가 있으면 그중 버전이 가장 높은 것의 정보, 없으면 null.
        public static UpdateInfo Check()
        {
            string json;
            try { json = GetText(ApiRoot + "repos/" + Repo + "/releases?per_page=30"); }
            catch (WebException ex) { throw Explain(ex); }

            var releases = new JavaScriptSerializer().DeserializeObject(json) as object[];
            if (releases == null) throw new InvalidOperationException("릴리스 정보를 읽지 못했어요");
            UpdateInfo best = null;
            foreach (object r in releases)
            {
                var rel = r as Dictionary<string, object>;
                if (rel == null) continue;
                object draft;
                if (rel.TryGetValue("draft", out draft) && draft is bool && (bool)draft) continue;   // 아직 게시하지 않은 초안
                string tag = Str(rel, "tag_name");
                string version = tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? tag.Substring(1) : tag;
                // 버전으로 읽을 수 없는 태그, 지금 버전이나 이미 고른 것보다 높지 않은 릴리스는 건너뛴다.
                if (!IsVersion(version) || Compare(version, best != null ? best.Version : AppVersion.Text) <= 0) continue;
                UpdateInfo info = FromAssets(rel, version);
                if (info != null) best = info;
            }
            return best;
        }

        // 릴리스에 올라온 실행 파일 정보. 실행 파일이 없거나 정보가 이상한 릴리스면 null (그 릴리스는 건너뛴다).
        static UpdateInfo FromAssets(Dictionary<string, object> release, string version)
        {
            object list;
            release.TryGetValue("assets", out list);
            var assets = list as object[];
            if (assets == null) return null;
            foreach (object o in assets)
            {
                var a = o as Dictionary<string, object>;
                if (a == null || !string.Equals(Str(a, "name"), AssetName, StringComparison.OrdinalIgnoreCase)) continue;
                var info = new UpdateInfo();
                info.Version = version;
                info.AssetUrl = Str(a, "url");
                object size;
                try
                {
                    if (a.TryGetValue("size", out size) && size != null) info.Size = Convert.ToInt64(size, CultureInfo.InvariantCulture);
                }
                catch { return null; }
                string digest = Str(a, "digest");
                if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) info.Sha256 = digest.Substring(7);
                // 릴리스 정보에 적힌 주소라도 GitHub API 밖이면 받지 않는다.
                if (!info.AssetUrl.StartsWith(ApiRoot, StringComparison.OrdinalIgnoreCase) || info.Size <= 0 || info.Size > MaxSize) return null;
                return info;
            }
            return null;
        }

        // 새 실행 파일을 내려받아 확인한 뒤 지금 실행 파일과 바꾼다. 돌아오면 부른 쪽이 앱을 다시 시작한다.
        // 실패하면 지금 실행 파일은 그대로다.
        public static void Install(UpdateInfo info)
        {
            string exe = Application.ExecutablePath;
            string fresh = exe + ".new", old = exe + ".old";
            try
            {
                Download(info, fresh);
                Verify(info, fresh);
                // 실행 중인 파일은 덮어쓸 수 없지만 이름은 바꿀 수 있다. 옛 파일은 다음 실행이 지운다.
                TryDelete(old);
                File.Move(exe, old);
                try { File.Move(fresh, exe); }
                catch
                {
                    try { File.Move(old, exe); }
                    catch { }
                    throw;
                }
            }
            catch (WebException ex)
            {
                TryDelete(fresh);
                throw Explain(ex);
            }
            catch (UnauthorizedAccessException)
            {
                TryDelete(fresh);
                throw new InvalidOperationException("실행 파일 폴더에 쓸 수 없어요. 관리자 권한으로 재시작한 뒤 다시 눌러 주세요");
            }
            catch (IOException ex)
            {
                TryDelete(fresh);
                throw new InvalidOperationException("실행 파일을 바꾸지 못했어요: " + ex.Message);
            }
            catch
            {
                TryDelete(fresh);
                throw;
            }
        }

        // 지난 업데이트가 남긴 옛 실행 파일과 받다 만 파일을 지운다. 옛 프로세스가 아직 끝나지 않았으면 다음에 다시 한다.
        // 설치 중에는 부르지 않는다 (받는 중인 파일을 지우게 된다).
        public static void CleanupLeftovers()
        {
            string exe = Application.ExecutablePath;
            TryDelete(exe + ".old");
            TryDelete(exe + ".new");
        }

        static void Download(UpdateInfo info, string path)
        {
            // 실행 파일 주소는 서명된 저장소 주소로 넘겨 준다(302). 자동으로 따라가지 않고, 넘겨받은 주소가 https인지 본 뒤 직접 연다.
            HttpWebRequest req = NewRequest(info.AssetUrl, "application/octet-stream");
            req.AllowAutoRedirect = false;
            var resp = (HttpWebResponse)req.GetResponse();
            try
            {
                int code = (int)resp.StatusCode;
                if (code >= 300 && code < 400)
                {
                    string location = resp.Headers[HttpResponseHeader.Location];
                    resp.Close();
                    resp = null;
                    if (string.IsNullOrEmpty(location) || !location.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("실행 파일을 받을 주소를 얻지 못했어요");
                    resp = (HttpWebResponse)NewRequest(location, "application/octet-stream").GetResponse();
                }
                using (Stream src = resp.GetResponseStream())
                using (var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buf = new byte[81920];
                    long total = 0;
                    int n;
                    while ((n = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        total += n;
                        if (total > info.Size) throw new InvalidOperationException("내려받은 파일이 릴리스에 적힌 크기보다 커요");
                        dst.Write(buf, 0, n);
                    }
                }
            }
            finally
            {
                if (resp != null) resp.Close();
            }
        }

        // 받은 파일이 릴리스의 그 파일이고, 지금 것보다 새 PingWatch인지 확인한다.
        static void Verify(UpdateInfo info, string path)
        {
            if (new FileInfo(path).Length != info.Size) throw new InvalidOperationException("내려받은 파일 크기가 릴리스와 달라요");
            if (info.Sha256 != null && !string.Equals(Hash(path), info.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("내려받은 파일이 릴리스의 파일과 달라요");
            string name;
            try { name = AssemblyName.GetAssemblyName(path).Name; }
            catch { name = null; }
            if (!string.Equals(name, "PingWatch", StringComparison.Ordinal))
                throw new InvalidOperationException("내려받은 파일이 PingWatch 실행 파일이 아니에요");
            // 버전을 올리지 않고 올린 빌드로 바꾸면 다시 켠 뒤에도 같은 새 버전 알림이 되풀이된다.
            string built = (FileVersionInfo.GetVersionInfo(path).ProductVersion ?? "").Trim();
            if (!IsVersion(built) || Compare(built, AppVersion.Text) <= 0)
                throw new InvalidOperationException("릴리스의 실행 파일 버전(" + built + ")이 지금 버전보다 새것이 아니에요");
        }

        static string Hash(string path)
        {
            using (var sha = new SHA256CryptoServiceProvider())
            using (FileStream fs = File.OpenRead(path))
            {
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
            }
        }

        static string GetText(string url)
        {
            HttpWebRequest req = NewRequest(url, "application/vnd.github+json");
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var reader = new StreamReader(resp.GetResponseStream()))
            {
                return reader.ReadToEnd();
            }
        }

        static HttpWebRequest NewRequest(string url, string accept)
        {
            // 윈도우 설정에 따라 예전 TLS만 켜져 있을 수 있다. GitHub는 TLS 1.2 이상만 받는다.
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "PingWatch/" + AppVersion.Text;   // GitHub API는 User-Agent가 없는 요청을 거절한다
            req.Accept = accept;
            req.Timeout = TimeoutMs;
            req.ReadWriteTimeout = TimeoutMs;
            return req;
        }

        // GitHub가 돌려준 오류를 사용자가 할 일을 알 수 있는 말로 바꾼다.
        static Exception Explain(WebException ex)
        {
            int code = 0;
            var resp = ex.Response as HttpWebResponse;
            if (resp != null)
            {
                code = (int)resp.StatusCode;
                resp.Close();
            }
            if (code == 0) return new InvalidOperationException("GitHub에 연결하지 못했어요");
            if (code == 404) return new InvalidOperationException("릴리스 저장소를 찾지 못했어요");
            if (code == 403 || code == 429) return new InvalidOperationException("GitHub가 요청을 잠시 막았어요. 나중에 다시 확인해 주세요");
            return new InvalidOperationException("GitHub 응답 오류 " + code);
        }

        static string Str(Dictionary<string, object> map, string key)
        {
            object v;
            return map.TryGetValue(key, out v) && v is string ? (string)v : "";
        }

        static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch { }
        }

        // "1.2.3" 또는 "1.2.3-rc.1" 형식인가.
        public static bool IsVersion(string s)
        {
            int[] num;
            string pre;
            return Parse(s, out num, out pre);
        }

        // a가 b보다 새것이면 양수, 같으면 0, 옛것이면 음수. 숫자가 같으면 사전 릴리스(-rc.1 등)가 정식보다 낮다.
        // 읽지 못하는 값이 있으면 같다고 본다 (새 버전으로 치지 않는다).
        public static int Compare(string a, string b)
        {
            int[] x, y;
            string px, py;
            if (!Parse(a, out x, out px) || !Parse(b, out y, out py)) return 0;
            for (int i = 0; i < 3; i++)
            {
                if (x[i] != y[i]) return x[i] < y[i] ? -1 : 1;
            }
            if (px.Length == 0 || py.Length == 0) return px.Length == 0 ? (py.Length == 0 ? 0 : 1) : -1;
            string[] p = px.Split('.'), q = py.Split('.');
            for (int i = 0; i < p.Length && i < q.Length; i++)
            {
                int m, n;
                bool pm = int.TryParse(p[i], NumberStyles.None, CultureInfo.InvariantCulture, out m);
                bool qn = int.TryParse(q[i], NumberStyles.None, CultureInfo.InvariantCulture, out n);
                // 숫자끼리는 크기로, 글자끼리는 글자 순으로, 섞이면 숫자가 낮다.
                int c = pm && qn ? m.CompareTo(n) : pm ? -1 : qn ? 1 : string.CompareOrdinal(p[i], q[i]);
                if (c != 0) return c < 0 ? -1 : 1;
            }
            return p.Length.CompareTo(q.Length);
        }

        static bool Parse(string s, out int[] num, out string pre)
        {
            num = new int[3];
            pre = "";
            if (string.IsNullOrEmpty(s)) return false;
            int plus = s.IndexOf('+');   // 빌드 정보는 비교하지 않는다
            if (plus >= 0) s = s.Substring(0, plus);
            int dash = s.IndexOf('-');
            string core = dash >= 0 ? s.Substring(0, dash) : s;
            if (dash >= 0)
            {
                pre = s.Substring(dash + 1);
                if (pre.Length == 0) return false;
            }
            string[] parts = core.Split('.');
            if (parts.Length != 3) return false;
            for (int i = 0; i < 3; i++)
            {
                if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out num[i])) return false;
            }
            return true;
        }
    }
}
