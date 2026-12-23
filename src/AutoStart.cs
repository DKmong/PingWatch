using System;
using System.IO;
using System.Security.Principal;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PingWatch
{
    // 윈도우를 켜면 자동으로 시작.
    // 관리자 권한으로 켜져 있을 때 등록하면 작업 스케줄러에 '가장 높은 권한'으로 넣어서, 로그온할 때 권한 확인 창 없이 관리자로 뜬다.
    // 아니면 사용자별 시작 프로그램(Run 키)에 넣는다. 둘 다 있으면 두 번 켜져 창이 튀어나오므로 하나만 둔다.
    static class AutoStart
    {
        public enum Mode { Off, User, Admin }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "PingWatch";
        const string Arguments = "/tray";

        // 작업 스케줄러는 PC 전체에서 하나라, 여러 사용자가 저마다 켤 수 있게 사용자 이름을 붙인다.
        static string TaskName { get { return "PingWatch " + Environment.UserName; } }

        // 지금 등록된 방식. 이 실행 파일이 아닌 것(옮기기 전의 자리 등)을 가리키면 꺼진 것으로 본다.
        public static Mode Current()
        {
            try
            {
                dynamic task = FindTask(Root());
                if (task != null && Same((string)task.Definition.Actions[1].Path)) return Mode.Admin;
            }
            catch (UnauthorizedAccessException) { return Mode.Admin; }   // 관리자로 등록한 작업이 있는데 일반 권한이라 들여다볼 수 없다
            catch { }
            try
            {
                using (RegistryKey k = Native.OpenUserKey(RunKey, false))
                {
                    string v = k == null ? null : k.GetValue(RunName) as string;
                    if (v != null && v.StartsWith("\"", StringComparison.Ordinal) && Same(v.Substring(1, Math.Max(0, v.IndexOf('"', 1) - 1)))) return Mode.User;
                }
            }
            catch { }
            return Mode.Off;
        }

        static bool Same(string path)
        {
            try { return string.Equals(Path.GetFullPath(path), Path.GetFullPath(Application.ExecutablePath), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        // 켜거나 끈다. 안 되면 사용자에게 보여 줄 말을 담은 예외.
        public static void Set(bool on, bool isAdmin)
        {
            // 다른 관리자 계정으로 권한을 올려 켰으면, 로그온하는 사람은 그 관리자가 아니라서 작업을 만들어도 뜨지 않는다.
            bool elevated = on && isAdmin && Native.SessionUserSid() == null;
            try
            {
                if (elevated) Register(TaskName, true, 3);
                else RemoveTask();
            }
            catch (UnauthorizedAccessException)
            {
                throw new InvalidOperationException("관리자 권한으로 등록한 자동 시작이 있어요. 관리자 권한으로 재시작한 뒤 다시 저장해 주세요");
            }
            using (RegistryKey k = Native.CreateUserKey(RunKey))
            {
                if (on && !elevated) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" " + Arguments, RegistryValueKind.String);
                else k.DeleteValue(RunName, false);
            }
        }

        // ---------- 작업 스케줄러 (schtasks를 띄우지 않고 직접 부른다) ----------

        static dynamic Service()
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
            service.Connect();
            return service;
        }

        static dynamic Root()
        {
            return Service().GetFolder("\\");
        }

        // 없으면 null.
        static dynamic FindTask(dynamic folder)
        {
            try { return folder.GetTask(TaskName); }
            catch (FileNotFoundException) { return null; }
        }

        static void RemoveTask()
        {
            dynamic folder = Root();
            if (FindTask(folder) != null) folder.DeleteTask(TaskName, 0);
        }

        // flags: 6 = 만들거나 고치기, 1 = 형식만 확인 (시험용). logon: 3 = 로그온한 사용자의 토큰.
        internal static string Register(string name, bool highest, int logon, int flags = 6)
        {
            string user;
            using (WindowsIdentity me = WindowsIdentity.GetCurrent()) user = me.Name;
            dynamic service = Service();
            dynamic task = service.NewTask(0);
            task.RegistrationInfo.Description = "로그온할 때 PingWatch를 트레이에서 시작";
            task.Principal.UserId = user;
            task.Principal.LogonType = logon;
            task.Principal.RunLevel = highest ? 1 : 0;
            // 기본값으로 두면 노트북 배터리에서는 안 켜지고, 켠 지 3일이 지나면 윈도우가 앱을 끈다.
            task.Settings.DisallowStartIfOnBatteries = false;
            task.Settings.StopIfGoingOnBatteries = false;
            task.Settings.ExecutionTimeLimit = "PT0S";
            task.Settings.MultipleInstances = 2;   // 이미 돌고 있으면 새로 켜지 않는다
            task.Settings.Priority = 5;            // 기본값(7)은 디스크와 메모리까지 뒷순위로 밀린다
            dynamic trigger = task.Triggers.Create(9);   // 로그온할 때
            trigger.UserId = user;
            dynamic action = task.Actions.Create(0);     // 프로그램 실행
            action.Path = Application.ExecutablePath;
            action.Arguments = Arguments;
            action.WorkingDirectory = Path.GetDirectoryName(Application.ExecutablePath);
            service.GetFolder("\\").RegisterTaskDefinition(name, task, flags, null, null, logon);
            return (string)task.XmlText;
        }
    }
}
