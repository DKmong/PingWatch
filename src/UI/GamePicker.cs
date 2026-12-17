using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace PingWatch
{
    // 찾은 게임 한 줄: 체크 상자 · 이름 · 실행 파일 · 출처 · (짐작이면) '추정'. 줄을 누르면 체크가 바뀐다.
    sealed class GameCheckList : ScrollList<FoundGame>
    {
        public readonly HashSet<string> Checked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // 첫 실행 파일 이름 기준

        public GameCheckList()
        {
            EmptyText = "찾는 중이에요...";
        }

        protected override bool Clickable { get { return true; } }

        protected override void OnItemClick(FoundGame g)
        {
            if (!Checked.Remove(g.Exes[0])) Checked.Add(g.Exes[0]);
            Invalidate();
        }

        protected override int MeasureItem(FoundGame g, int width)
        {
            return S(56);
        }

        protected override void DrawItem(Graphics g, FoundGame item, Rectangle r, bool hover)
        {
            bool on = Checked.Contains(item.Exes[0]);
            Theme.Box(g, r, hover ? Theme.CardHi : Theme.Card, on ? Theme.Fade(Theme.Accent, 160) : Theme.Border, S(10));
            var box = new Rectangle(r.X + S(16), r.Y + (r.Height - S(20)) / 2, S(20), S(20));
            Theme.Box(g, box, on ? Theme.Accent : Theme.Input, on ? Color.Transparent : Theme.Border, S(5));
            if (on) Theme.Draw(g, "\uE73E", Theme.Glyph(8.5f), Color.White, box, Theme.C);

            // 오른쪽 칩부터 그려서 이름이 쓸 수 있는 폭을 정한다.
            int right = r.Right - S(14), chipH = S(22), chipY = r.Y + (r.Height - chipH) / 2;
            Font cf = Theme.Ui(8f);
            if (!item.Exact)
            {
                int w = Theme.Measure("추정", cf).Width + S(16);
                right -= w;
                Theme.Chip(g, "추정", cf, Theme.Warn, Theme.Fade(Theme.Warn, 40), right, chipY, chipH);
                right -= S(6);
            }
            int sw = Theme.Measure(item.Source, cf).Width + S(16);
            right -= sw;
            Theme.Chip(g, item.Source, cf, Theme.Sub, Theme.Bg, right, chipY, chipH);

            int x = box.Right + S(14), tw = Math.Max(0, right - S(10) - x);
            Theme.Draw(g, item.Name, Theme.Bold(9.5f), Theme.Text, new Rectangle(x, r.Y + S(9), tw, S(20)), Theme.L);
            Theme.Draw(g, string.Join(", ", item.Exes), Theme.Ui(8.5f), Theme.Sub, new Rectangle(x, r.Y + S(29), tw, S(18)), Theme.L);
        }
    }

    // '설치된 게임 찾기' 창. 찾기는 읽기만 하고, 고른 결과는 부르는 쪽이 입력 칸에 넣는다 (저장은 사용자가).
    sealed class GamePickerForm : Form
    {
        readonly GameCheckList list = new GameCheckList();
        readonly FlatButton ok = new FlatButton("넣기", true);
        readonly FlatButton cancel = new FlatButton("취소", false);
        readonly HashSet<string> current;
        List<FoundGame> found = new List<FoundGame>();
        string status = "Steam, Epic, 라이엇 기록, 프로그램 설치 목록, 지금 켜져 있는 게임에서 찾는 중이에요";

        public GamePickerForm(IEnumerable<string> currentExes)
        {
            current = new HashSet<string>(currentExes, StringComparer.OrdinalIgnoreCase);
            Text = "설치된 게임 찾기";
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
            ClientSize = new Size(Theme.S(600), Theme.S(540));
            list.BackColor = Theme.Bg;
            Controls.Add(list);
            Controls.Add(ok);
            Controls.Add(cancel);
            ok.Enabled = false;
            ok.Click += delegate
            {
                DialogResult = DialogResult.OK;
                Close();
            };
            cancel.Click += delegate
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };
        }

        // 고른 게임들의 실행 파일 이름
        public IEnumerable<string> CheckedExes
        {
            get { return found.Where(g => list.Checked.Contains(g.Exes[0])).SelectMany(g => g.Exes); }
        }

        // 이번에 찾은 모든 실행 파일 이름 (체크를 푼 게임을 목록에서 빼는 데 쓴다)
        public IEnumerable<string> ScannedExes
        {
            get { return found.SelectMany(g => g.Exes); }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.DarkTitleBar(Handle);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // 큰 게임 폴더를 훑을 수 있어 창을 멈추지 않게 따로 돈다.
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<FoundGame> result;
                try { result = GameScan.Run(); }
                catch { result = new List<FoundGame>(); }
                try { BeginInvoke(new Action(delegate { ShowResults(result); })); }
                catch { }   // 그 사이 창이 닫힘
            });
        }

        void ShowResults(List<FoundGame> result)
        {
            found = result;
            foreach (FoundGame g in found)
                if (g.Exes.Any(x => current.Contains(x))) list.Checked.Add(g.Exes[0]);
            list.EmptyText = "찾은 게임이 없어요";
            list.SetItems(found);
            status = found.Count > 0
                ? "체크한 게임은 게임 모드가 제한에서 빼 주고, 켜져 있는 동안 버벅임을 기록해요. '추정'은 실행 파일을 짐작한 것이에요. 목록에 없는 게임은 게임 칸에 실행 파일 이름을 직접 적어 주세요."
                : "게임을 못 찾았어요. 게임 중에 작업 관리자 › 세부 정보 탭에서 실행 파일 이름을 확인해 게임 칸에 직접 적어 주세요.";
            ok.Enabled = found.Count > 0;
            Invalidate();
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int pad = Theme.S(20), bh = Theme.S(38);
            list.SetBounds(pad, Theme.S(96), ClientSize.Width - pad * 2, ClientSize.Height - Theme.S(96) - bh - pad * 2);
            int cw = Math.Max(Theme.S(90), cancel.PreferredWidth), ow = Math.Max(Theme.S(90), ok.PreferredWidth);
            int by = ClientSize.Height - pad - bh;
            cancel.SetBounds(ClientSize.Width - pad - cw, by, cw, bh);
            ok.SetBounds(cancel.Left - Theme.S(10) - ow, by, ow, bh);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            int pad = Theme.S(20), w = ClientSize.Width - pad * 2;
            Theme.Draw(e.Graphics, "설치된 게임", Theme.Bold(13f), Theme.Text, new Rectangle(pad, Theme.S(16), w, Theme.S(28)), Theme.L);
            Theme.Draw(e.Graphics, status, Theme.Ui(8.5f), Theme.Sub, new Rectangle(pad, Theme.S(48), w, Theme.S(40)),
                Theme.Wrap | TextFormatFlags.EndEllipsis);
        }
    }
}
