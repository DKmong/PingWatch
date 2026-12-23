using System;
using System.Drawing;
using System.Net;
using System.Threading;
using System.Windows.Forms;

namespace PingWatch
{
    // '회선 검사' 창: 회선을 잠깐 꽉 채우고 그때 핑이 얼마나 늘어나는지 보여 준다. 검사하는 동안 감시는 세워 둔다 (검사가 만든 튐이 기록되지 않게).
    sealed class LineTestForm : Form
    {
        readonly TrayApp app;
        readonly FlatButton start = new FlatButton("검사 시작", true);
        readonly FlatButton close = new FlatButton("닫기", false);
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        LineTest test;            // 돌고 있는 검사 (없으면 null)
        LineTestResult result;
        string message = "회선을 약 20초 동안 꽉 채워 보고 핑이 얼마나 늘어나는지 재요. 회선 속도에 따라 수십~수백 MB를 주고받으니 데이터 요금제(휴대폰 핫스팟, LTE)에서는 하지 마세요.\n\n" +
                         "검사하는 동안 다른 기기의 인터넷도 잠깐 느려져요.";

        public LineTestForm(TrayApp app)
        {
            this.app = app;
            result = app.Line;
            Text = "회선 검사";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Ui(9.5f);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            ClientSize = new Size(Theme.S(560), Theme.S(400));
            Controls.Add(start);
            Controls.Add(close);
            if (result != null) start.Text = "다시 검사";
            start.Click += delegate { Begin(); };
            close.Click += delegate { Close(); };
            timer.Interval = 100;
            timer.Tick += delegate { Invalidate(); };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.DarkTitleBar(Handle);
        }

        void Begin()
        {
            if (test != null) return;
            if (app.Game.RunningGames.Length > 0 || app.Game.Manual)
            {
                message = "게임 중에는 검사하지 않아요. 게임을 끝내고(게임 모드도 끄고) 다시 눌러 주세요.";
                Invalidate();
                return;
            }
            IPAddress target;
            double usual;
            int ifIndex;
            MonitorEngine eng = app.Engine;
            if (!eng.TestTarget(out target, out usual, out ifIndex))
            {
                message = "아직 인터넷 연결을 확인하는 중이에요. 잠시 뒤에 다시 눌러 주세요.";
                Invalidate();
                return;
            }
            var t = new LineTest(target, ifIndex, new LineTestResult
            {
                Net = eng.NetId, Usual = usual, Wireless = eng.Snapshot().Wireless, NoRouter = Categories.NoRouter, LinkMbps = Native.Link(ifIndex).Mbps,
            });
            test = t;
            result = null;
            message = "";
            start.Enabled = false;
            close.Text = "그만두기";
            PerformLayout();
            timer.Start();
            eng.Hold(true);
            var worker = new Thread(() =>
            {
                LineTestResult r = t.Run();
                eng.Hold(false);
                try { BeginInvoke(new Action(delegate { Finished(r); })); }
                catch { }   // 창을 닫았다
            });
            worker.IsBackground = true;
            worker.Start();
        }

        void Finished(LineTestResult r)
        {
            test = null;
            timer.Stop();
            start.Enabled = true;
            start.Text = "다시 검사";
            close.Text = "닫기";
            PerformLayout();
            result = r;
            if (r != null && r.Error == null && !r.Crowded) app.Line = r;   // 붐빌 때 잰 속도로 QoS 숫자를 정하면 안 된다
            Invalidate();
        }

        protected override bool ProcessDialogKey(Keys k)
        {
            if (k != Keys.Escape) return base.ProcessDialogKey(k);
            Close();
            return true;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // 닫으면 검사도 멈춘다. 감시는 검사 스레드가 끝나면서 다시 돌린다.
            if (test != null) test.Cancel();
            timer.Stop();
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int pad = Theme.S(20), bh = Theme.S(38), by = ClientSize.Height - pad - bh;
            int cw = Math.Max(Theme.S(90), close.PreferredWidth), sw = Math.Max(Theme.S(110), start.PreferredWidth);
            close.SetBounds(ClientSize.Width - pad - cw, by, cw, bh);
            start.SetBounds(close.Left - Theme.S(10) - sw, by, sw, bh);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int pad = Theme.S(20), w = ClientSize.Width - pad * 2;
            Theme.Draw(g, "회선 검사", Theme.Bold(13f), Theme.Text, new Rectangle(pad, Theme.S(16), w, Theme.S(28)), Theme.L);
            Theme.Draw(g, "회선을 꽉 채워도 게임 핑이 버티는지 확인하고, 공유기 QoS에 넣을 숫자를 알려 줘요", Theme.Ui(8.5f), Theme.Sub,
                new Rectangle(pad, Theme.S(46), w, Theme.S(18)), Theme.L);
            var body = new Rectangle(pad, Theme.S(78), w, start.Top - Theme.S(78) - Theme.S(16));
            LineTest t = test;
            if (t != null) RenderRunning(g, body, t);
            else if (result != null) RenderResult(g, body, result);
            else Theme.Draw(g, message.Length > 0 ? message : "검사를 그만뒀어요.", Theme.Ui(9.5f), Theme.Sub, body, Theme.Wrap);
        }

        static void RenderRunning(Graphics g, Rectangle r, LineTest t)
        {
            string step = t.Now == LineTest.Step.Idle ? "쉴 때의 핑을 재는 중이에요" : t.Now == LineTest.Step.Download ? "내려받으면서 재는 중이에요" : "올리면서 재는 중이에요";
            Theme.Draw(g, step, Theme.Bold(10.5f), Theme.Text, new Rectangle(r.X, r.Y, r.Width, Theme.S(24)), Theme.L);
            int half = r.Width / 2;
            Big(g, new Rectangle(r.X, r.Y + Theme.S(44), half, Theme.S(80)), "속도", t.Now == LineTest.Step.Idle ? "-" : LineTestResult.Speed(t.LiveMbps), Theme.Accent);
            Big(g, new Rectangle(r.X + half, r.Y + Theme.S(44), half, Theme.S(80)), "핑", Fmt.Ms(t.LivePing), Theme.Text);
            var bar = new Rectangle(r.X, r.Y + Theme.S(150), r.Width, Theme.S(8));
            Theme.Box(g, bar, Theme.CardHi, Color.Transparent, Theme.S(4));
            int fill = (int)(bar.Width * Math.Min(1f, t.Progress));
            if (fill > Theme.S(8)) Theme.Box(g, new Rectangle(bar.X, bar.Y, fill, bar.Height), Theme.Accent, Color.Transparent, Theme.S(4));
        }

        static void Big(Graphics g, Rectangle r, string label, string value, Color c)
        {
            Theme.Draw(g, label, Theme.Ui(8.5f), Theme.Sub, new Rectangle(r.X, r.Y, r.Width, Theme.S(18)), Theme.L);
            Theme.Draw(g, value, Theme.Num(22f), c, new Rectangle(r.X, r.Y + Theme.S(20), r.Width, Theme.S(44)), Theme.L);
        }

        static void RenderResult(Graphics g, Rectangle r, LineTestResult t)
        {
            if (t.Error != null)
            {
                Theme.Draw(g, t.Error, Theme.Ui(9.5f), Theme.Bad, r, Theme.Wrap);
                return;
            }
            int cw = r.Width / 3;
            string[] labels = { "쉴 때", "내려받는 동안", "올리는 동안" };
            double[] pings = { t.Idle, t.Down, t.Up };
            string[] speeds = { "", LineTestResult.Speed(t.DownMbps), LineTestResult.Speed(t.UpMbps) };
            for (int i = 0; i < 3; i++)
            {
                double rise = pings[i] - t.Idle;
                Color c = i == 0 || double.IsNaN(rise) ? Theme.Text : ColorOf(rise);
                var col = new Rectangle(r.X + i * cw, r.Y, cw, Theme.S(100));
                Big(g, col, labels[i], Fmt.Ms(pings[i]), c);
                string sub = i == 0 ? (double.IsNaN(t.Usual) ? "" : "평소 " + Fmt.Ms(t.Usual)) : speeds[i] + (rise >= 1 ? " · 핑 +" + Fmt.Ms(rise) : "");
                Theme.Draw(g, sub, Theme.Ui(8.5f), Theme.Sub, new Rectangle(col.X, col.Y + Theme.S(66), col.Width, Theme.S(18)), Theme.L);
            }
            Color tone = t.Crowded ? Theme.Warn : ColorOf(t.Rise);
            string title, text;
            if (t.Crowded)
            {
                title = "지금 회선이 이미 붐비고 있어요";
                text = "검사를 시작하기 전부터 핑이 " + Fmt.Ms(t.Idle) + "예요 (평소 " + Fmt.Ms(t.Usual) + "). 같은 회선의 다른 기기가 크게 쓰고 있거나 통신사 쪽이 막힌 거예요" +
                       (t.Wireless ? " (와이파이 신호가 약해도 이래요)" : "") + ". 그래서 위의 속도는 이 회선의 원래 속도가 아니에요.\n" +
                       "다른 기기를 확인하고 조용할 때 다시 검사해 주세요. 아무도 안 쓰는데 이렇다면 '지난 기록'의 보고서로 통신사에 문의하세요.";
            }
            else if (!t.NeedsQos)
            {
                title = t.OwnLimit ? "이 PC가 낼 수 있는 속도까지는 핑이 버텨요" : "꽉 채워도 끄떡없어요";
                text = t.OwnLimit
                    ? "다만 " + (t.Wireless ? "와이파이" : "랜카드 링크(" + t.LinkMbps + "Mbps)") + "의 속도까지만 채운 거예요. 회선이 이보다 빠르면, 다른 기기가 더 채웠을 때는 달라질 수 있어요." +
                      (t.Wireless ? " 유선으로 연결해서 다시 재면 정확해요." : "")
                    : "회선을 다 써도 핑이 거의 늘지 않아요. " + (t.NoRouter ? "" : "공유기 QoS는 켤 필요가 없어요. ") + "그런데도 튄다면 원인은 회선 사용량이 아니라 다른 곳에 있어요.";
            }
            else
            {
                bool up = !(t.Up - t.Idle < t.Down - t.Idle);
                title = (t.OwnLimit ? "크게 쓰는 동안 핑이 " : "회선이 꽉 차면 핑이 ") + Fmt.Ms(t.Rise) + " 늘어요";
                text = (t.NoRouter ? "이 PC에서 " : "누군가 ") + (up ? "파일을 올리거나 사진을 백업하면" : "크게 내려받으면") + " 게임이 튈 수 있어요. " + Remedy(t);
            }
            int y = r.Y + Theme.S(108);
            Theme.Box(g, new Rectangle(r.X, y, r.Width, r.Bottom - y), Theme.Card, Theme.Border, Theme.S(12));
            Theme.Draw(g, title, Theme.Bold(10.5f), tone, new Rectangle(r.X + Theme.S(16), y + Theme.S(12), r.Width - Theme.S(32), Theme.S(24)), Theme.L);
            Theme.Draw(g, text, Theme.Ui(9f), Theme.Text, new Rectangle(r.X + Theme.S(16), y + Theme.S(42), r.Width - Theme.S(32), r.Bottom - y - Theme.S(50)), Theme.Wrap);
        }

        // 늘어난 핑을 줄이는 방법. 잰 속도가 회선의 속도라고 할 수 있을 때만 QoS 숫자를 말한다.
        static string Remedy(LineTestResult t)
        {
            if (t.NoRouter) return "공유기가 없는 연결이라 QoS는 쓸 수 없어요.\n게임할 때는 이 PC의 다운로드와 업로드를 멈추거나 게임 모드의 업로드 제한을 켜세요.";
            if (t.Wireless)
                return "\n와이파이로 재서, 회선이 아니라 와이파이 구간에서 늘어난 것일 수도 있어요. 유선으로 연결해서 다시 검사하면 공유기 QoS에 넣을 숫자를 알려 드려요.";
            if (t.OwnLimit)
                return "공유기 QoS로 막을 수 있어요.\n잰 속도가 랜카드 링크(" + t.LinkMbps + "Mbps)에 거의 닿아서 회선의 진짜 속도는 더 빠를 수 있어요. 전체 대역폭에는 가입한 인터넷 상품 속도의 90%를 넣으세요.";
            return "공유기 QoS로 막을 수 있어요.\n전체 대역폭: 다운로드 " + LineTestResult.Qos(t.DownMbps) + "Mbps · 업로드 " + LineTestResult.Qos(t.UpMbps) + "Mbps (잰 속도의 90%)\n" +
                   "이 PC만의 문제면 게임 모드의 업로드 제한으로도 충분해요.";
        }

        public static Color ColorOf(double rise)
        {
            return rise < 30 ? Theme.Ok : rise < 100 ? Theme.Warn : Theme.Bad;
        }
    }
}
