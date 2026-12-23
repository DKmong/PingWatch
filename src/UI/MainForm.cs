using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PingWatch
{
    sealed class MainForm : Form
    {
        readonly TrayApp app;
        public readonly Sidebar Side = new Sidebar();
        public readonly ChecksPage Checks;
        public readonly OptimizePage Optimize;
        readonly Panel host = new Panel();
        readonly Page[] pages;
        int current;

        // 내용이 다 들어가는 최소 창 크기(배율 1 기준). 최적화 화면의 게임 모드 카드가 다 들어가는 높이.
        const int MinClientW = 940, MinClientH = 700;
        // pages 배열에서 화면의 위치. 사이드바의 순서와 같다.
        public const int EventsIndex = 1, HistoryIndex = 2, StutterIndex = 4, ChecksIndex = 5, OptimizeIndex = 6, SettingsIndex = 7;

        // 모니터 배율대로 키우되, 그 배율로 최소 창이 작업 영역에 안 들어가면(예: 1366x768에 125%)
        // 들어가는 만큼만 키운다. 제목 표시줄과 여백 몫으로 40을 더해 계산한다.
        // 0.75배 밑으로는 글자가 너무 작아져서 더 줄이지 않는다.
        public static float FitScale(int dpi, Rectangle workArea)
        {
            float s = dpi > 0 ? dpi / 96f : Theme.Scale;
            float fit = Math.Min(workArea.Width / (MinClientW + 40f), workArea.Height / (MinClientH + 40f));
            return Math.Max(0.75f, Math.Min(s, fit));
        }

        public MainForm(TrayApp app)
        {
            this.app = app;
            Text = "PingWatch · 핑 튐 감시기";
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Ui(9.5f);
            StartPosition = FormStartPosition.CenterScreen;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(Math.Min(Theme.S(1100), wa.Width - 40), Math.Min(Theme.S(720), wa.Height - 40));
            MinimumSize = SizeFromClientSize(new Size(Math.Min(Theme.S(MinClientW), wa.Width - 40), Math.Min(Theme.S(MinClientH), wa.Height - 40)));
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }

            Checks = new ChecksPage(app);
            Optimize = new OptimizePage(app);
            pages = new Page[] { new DashboardPage(app), new EventsPage(app), new HistoryPage(app), new GuidePage(app), new StutterPage(app), Checks, Optimize, new SettingsPage(app) };
            host.Dock = DockStyle.Fill;
            host.BackColor = Theme.Bg;
            foreach (Page p in pages)
            {
                p.Dock = DockStyle.Fill;
                p.Visible = false;
                host.Controls.Add(p);
            }
            pages[0].Visible = true;
            Side.Dock = DockStyle.Left;
            Side.Width = Theme.S(232);
            Side.Footer = "X로 닫아도 계속 감시해요";
            Controls.Add(host);
            Controls.Add(Side);
            host.BringToFront();   // Fill 컨트롤이 맨 앞이어야 Left 사이드바를 뺀 나머지를 채운다
            Side.PageSelected += ShowPage;
        }

        public void ShowPage(int index)
        {
            current = index;
            for (int i = 0; i < pages.Length; i++) pages[i].Visible = i == index;
            Side.SelectedIndex = index;
            app.RefreshNow(true);
        }

        // Ctrl+1~8로 화면을 바로 열고, Ctrl+Tab으로 다음 화면, Ctrl+Shift+Tab으로 앞 화면.
        protected override bool ProcessCmdKey(ref Message msg, Keys keys)
        {
            Keys key = keys & Keys.KeyCode;
            if ((keys & Keys.Control) != 0 && (keys & Keys.Alt) == 0)
            {
                if (key >= Keys.D1 && key < Keys.D1 + pages.Length)
                {
                    ShowPage(key - Keys.D1);
                    return true;
                }
                if (key == Keys.Tab)
                {
                    ShowPage((current + ((keys & Keys.Shift) != 0 ? pages.Length - 1 : 1)) % pages.Length);
                    return true;
                }
            }
            return base.ProcessCmdKey(ref msg, keys);
        }

        public void UpdateView(EngineSnapshot s, bool force)
        {
            pages[current].UpdateView(app, s, force);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.DarkTitleBar(Handle);
            ApplyScale(Native.DpiForWindow(Handle), Screen.FromHandle(Handle).WorkingArea);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct NativeRect
        {
            public int Left, Top, Right, Bottom;
        }

        bool sysClosing;      // SC_CLOSE 처리 중 (X, Alt+F4, 시스템 메뉴, 작업 표시줄)
        bool sessionEnding;   // WM_QUERYENDSESSION / WM_ENDSESSION 처리 중

        protected override void WndProc(ref Message m)
        {
            const int WM_DPICHANGED = 0x02E0;
            const int WM_SYSCOMMAND = 0x0112;
            const int WM_QUERYENDSESSION = 0x0011;
            const int WM_ENDSESSION = 0x0016;
            const int SC_CLOSE = 0xF060;
            if (m.Msg == WM_SYSCOMMAND && ((int)(m.WParam.ToInt64() & 0xFFF0)) == SC_CLOSE)
            {
                bool prev = sysClosing;
                sysClosing = true;
                try { base.WndProc(ref m); }
                finally { sysClosing = prev; }
                return;
            }
            if (m.Msg == WM_QUERYENDSESSION || m.Msg == WM_ENDSESSION)
            {
                bool prev = sessionEnding;
                sessionEnding = true;
                try { base.WndProc(ref m); }
                finally { sessionEnding = prev; }
                return;
            }
            if (m.Msg == WM_DPICHANGED)
            {
                // 배율이 다른 모니터로 옮겨짐: 새 배율로 다시 그리고, 윈도우가 제안한 크기로 맞춘다.
                // 배율을 화면에 맞춰 줄였을 수 있어서 제안 크기가 화면보다 크면 화면 안으로 자른다.
                var r = (NativeRect)Marshal.PtrToStructure(m.LParam, typeof(NativeRect));
                Rectangle suggested = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                Rectangle area = Screen.FromRectangle(suggested).WorkingArea;
                ApplyScale((int)(m.WParam.ToInt64() & 0xFFFF), area);
                SetBounds(suggested.X, suggested.Y, Math.Min(suggested.Width, area.Width), Math.Min(suggested.Height, area.Height));
                return;
            }
            base.WndProc(ref m);
        }

        void ApplyScale(int dpi, Rectangle area)
        {
            bool changed = Theme.SetScale(FitScale(dpi, area));
            // 배율이 그대로여도 옮겨 간 화면이 작을 수 있어 최소 크기는 항상 그 화면에 맞춰 다시 잡는다.
            MinimumSize = SizeFromClientSize(new Size(Math.Min(Theme.S(MinClientW), area.Width - 40), Math.Min(Theme.S(MinClientH), area.Height - 40)));
            if (!changed) return;
            Font = Theme.Ui(9.5f);
            Side.Width = Theme.S(232);
            NotifyScale(this);
            PerformLayout();
            Invalidate(true);
        }

        static void NotifyScale(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                var canvas = c as Canvas;
                if (canvas != null) canvas.ScaleChanged();
                c.PerformLayout();
                NotifyScale(c);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // 닫기 요청은 메시지로 가린다. CloseReason은 취소된 닫기의 값이 남아 있어서 믿을 수 없다.
            // - 앱 종료 중이거나 세션이 끝나는 중: 그대로 닫는다.
            // - SC_CLOSE (X, Alt+F4, 시스템 메뉴, 작업 표시줄): 창만 숨기고 트레이에서 계속 감시한다.
            // - 그 밖의 닫기 (작업 관리자, taskkill, 설치 프로그램): 요약을 남기고 정상 종료한다.
            if (app.Exiting || sessionEnding)
            {
                base.OnFormClosing(e);
                return;
            }
            e.Cancel = true;
            if (sysClosing) Hide();
            else BeginInvoke(new Action(app.ExitApp));
        }
    }
}
