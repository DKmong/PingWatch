using System;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

namespace PingWatch
{
    static class Program
    {
        const string MutexName = @"Local\PingWatch.SingleInstance";
        const string ShowEventName = @"Local\PingWatch.Show";

        // 인자: /tray 창 없이 트레이로 시작, /restart 관리자 재시작(이전 인스턴스가 끝날 때까지 기다림)
        [STAThread]
        static void Main(string[] args)
        {
            bool restart = HasArg(args, "/restart");
            bool hidden = HasArg(args, "/tray");

            // 하나만 실행한다. 이미 떠 있으면 그 창을 앞으로 부르고 끝낸다.
            // /restart는 이전 인스턴스가 윈도우 설정을 되돌리고 끝날 때까지 넉넉히 기다린다.
            Mutex mutex = null;
            bool owned;
            try
            {
                mutex = new Mutex(false, MutexName);
                owned = mutex.WaitOne(restart ? 45000 : 0);
            }
            catch (AbandonedMutexException) { owned = true; }
            catch (UnauthorizedAccessException) { owned = false; }   // 관리자로 떠 있는 인스턴스가 있음
            if (!owned)
            {
                SignalShow();
                // 뮤텍스를 열지도 못했으면 기다릴 수 없다.
                if (restart || mutex == null) return;
                // 이전 인스턴스가 종료 중이면 신호를 무시한다. 곧 끝나면 이쪽이 새 인스턴스로 이어서 뜬다.
                try { owned = mutex.WaitOne(10000); }
                catch (AbandonedMutexException) { owned = true; }
                catch { owned = false; }
                if (!owned) return;
            }

            // 관리자로 떠 있어도 일반 권한의 두 번째 실행이 신호를 줄 수 있게 권한을 연다.
            EventWaitHandleSecurity security = null;
            try
            {
                security = new EventWaitHandleSecurity();
                using (WindowsIdentity me = WindowsIdentity.GetCurrent())
                {
                    security.AddAccessRule(new EventWaitHandleAccessRule(me.User, EventWaitHandleRights.FullControl, AccessControlType.Allow));
                }
                security.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
                    EventWaitHandleRights.Synchronize | EventWaitHandleRights.Modify, AccessControlType.Allow));
            }
            catch { security = null; }

            EventWaitHandle show = null;
            try
            {
                if (security != null)
                {
                    bool createdNew;
                    show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName, out createdNew, security);
                }
                else show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            }
            catch { }
            // 종료 중이던 인스턴스에 보낸 신호가 남아 있으면 /tray로 시작해도 창이 뜨므로 지운다.
            try { if (show != null) show.Reset(); }
            catch { }

            // 게임보다 앞서지 않도록 우선순위를 낮춘다.
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch { }

            Application.ThreadException += (s, e) => LogCrash(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => LogCrash(e.ExceptionObject as Exception);
            Native.AllowTaskbarCreated();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayApp(hidden, show));

            try { mutex.ReleaseMutex(); }
            catch { }
        }

        static bool HasArg(string[] args, string name)
        {
            foreach (string a in args) if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static void SignalShow()
        {
            try
            {
                using (EventWaitHandle ev = EventWaitHandle.OpenExisting(ShowEventName, EventWaitHandleRights.Synchronize | EventWaitHandleRights.Modify)) ev.Set();
            }
            catch { }
        }

        internal static void LogCrash(Exception ex)
        {
            // 같은 예외가 타이머 틱마다 되풀이되면 파일이 끝없이 커지므로 1MB를 넘으면 더 쓰지 않는다.
            try
            {
                string path = Path.Combine(Settings.DataDir, "crash.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 1024 * 1024) return;
                File.AppendAllText(path, DateTime.Now + "  " + ex + Environment.NewLine);
            }
            catch { }
        }
    }
}
