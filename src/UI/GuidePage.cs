using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace PingWatch
{
    // 튐 해결 가이드 한 장: 고칠 수 있는지 · 이유 · 횟수 / 왜 / 의심 프로그램·시간대 / 할 일 (✓ 이미 됨, 숫자 할 일, · 참고).
    sealed class GuideList : ScrollList<GuideItem>
    {
        public Action OpenOptimize;

        public GuideList()
        {
            EmptyText = "아직 튐이 없어요. 튀면 원인별로 할 일을 정리해 드려요";
        }

        protected override bool Clickable { get { return true; } }

        protected override bool IsClickable(GuideItem it)
        {
            return it.OpensOptimize;
        }

        protected override void OnItemClick(GuideItem it)
        {
            if (OpenOptimize != null) OpenOptimize();
        }

        static Color ColorOf(Fixability f)
        {
            return f == Fixability.Yes ? Theme.Ok : f == Fixability.Partly ? Theme.Warn : Theme.Muted;
        }

        static string FixText(Fixability f)
        {
            return f == Fixability.Yes ? "고칠 수 있어요" : f == Fixability.Partly ? "일부 고칠 수 있어요" : "집에서 못 고쳐요";
        }

        int TextWidth(int width)
        {
            return width - S(40) - S(26);
        }

        protected override int MeasureItem(GuideItem it, int width)
        {
            int tw = TextWidth(width);
            int h = S(18) + S(26) + S(8);
            h += Theme.WrapHeight(it.Why, Theme.Ui(9f), width - S(40)) + S(6);
            if (it.Meta.Length > 0) h += Theme.WrapHeight(it.Meta, Theme.Ui(8.5f), width - S(40)) + S(6);
            h += S(6);
            foreach (GuideStep st in it.Steps) h += Math.Max(S(20), Theme.WrapHeight(st.Text, Theme.Ui(9f), tw)) + S(6);
            if (it.OpensOptimize) h += S(22);
            return h + S(12);
        }

        protected override void DrawItem(Graphics g, GuideItem it, Rectangle r, bool hover)
        {
            Color c = ColorOf(it.Fix);
            Theme.Box(g, r, hover && it.OpensOptimize ? Theme.CardHi : Theme.Card, Theme.Border, S(14));
            int x = r.X + S(20), w = r.Width - S(40), y = r.Y + S(18);

            int chipW = Theme.Chip(g, FixText(it.Fix), Theme.Bold(8.5f), c, Theme.Fade(c, 42), x, y, S(24));
            int pct = it.Total > 0 ? (int)Math.Round(100.0 * it.Count / it.Total) : 0;
            string count = it.Count + "회 · " + pct + "%";
            int countW = S(110);
            Theme.Draw(g, count, Theme.Num(10f), Theme.Text, new Rectangle(r.Right - S(20) - countW, y, countW, S(24)), Theme.R);
            Theme.Draw(g, SpikeKinds.Show(it.Kind), Theme.Bold(11f), Theme.Text, new Rectangle(x + chipW + S(10), y - S(2), w - chipW - S(10) - countW, S(28)), Theme.L);
            y += S(26) + S(8);

            int wh = Theme.WrapHeight(it.Why, Theme.Ui(9f), w);
            Theme.Draw(g, it.Why, Theme.Ui(9f), Theme.Sub, new Rectangle(x, y, w, wh), Theme.Wrap);
            y += wh + S(6);
            if (it.Meta.Length > 0)
            {
                int mh = Theme.WrapHeight(it.Meta, Theme.Ui(8.5f), w);
                Theme.Draw(g, it.Meta, Theme.Ui(8.5f), Theme.Warn, new Rectangle(x, y, w, mh), Theme.Wrap);
                y += mh + S(6);
            }
            y += S(6);

            int n = 0, tw = TextWidth(r.Width);
            foreach (GuideStep st in it.Steps)
            {
                int h = Math.Max(S(20), Theme.WrapHeight(st.Text, Theme.Ui(9f), tw));
                string mark;
                Color mc;
                if (st.State == StepState.Done) { mark = "✓"; mc = Theme.Ok; }
                else if (st.State == StepState.Todo) { mark = (++n).ToString(); mc = Theme.Accent; }
                else { mark = "·"; mc = Theme.Muted; }
                Theme.Draw(g, mark, Theme.Bold(9.5f), mc, new Rectangle(x, y, S(20), S(20)), Theme.C);
                Theme.Draw(g, st.Text, Theme.Ui(9f), st.State == StepState.Done ? Theme.Sub : Theme.Text, new Rectangle(x + S(26), y + S(1), tw, h), Theme.Wrap);
                y += h + S(6);
            }
            if (it.OpensOptimize)
                Theme.Draw(g, "누르면 최적화 화면으로 →", Theme.Ui(8.5f), Theme.Accent, new Rectangle(x, y + S(2), w, S(18)), Theme.L);
        }
    }

    sealed class GuidePage : Page
    {
        readonly GuideList list = new GuideList();
        MonitorEngine shownEngine;
        int shownCount = -1;
        FixInfo shownFix;
        Settings shownCfg;

        public GuidePage(TrayApp app)
        {
            Title = "튐 해결 가이드";
            Controls.Add(list);
            list.OpenOptimize = delegate
            {
                var f = FindForm() as MainForm;
                if (f != null) f.ShowPage(MainForm.OptimizeIndex);
            };
        }

        protected override void LayoutBody(Rectangle b)
        {
            list.SetBounds(b.X, b.Y, b.Width, b.Height);
        }

        public override void UpdateView(TrayApp app, EngineSnapshot s, bool force)
        {
            MonitorEngine eng = app.Engine;
            if (eng != shownEngine)
            {
                shownEngine = eng;
                force = true;
            }
            // 가이드는 튐 목록 · 점검 결과 · 설정으로만 만들어지므로 그중 하나가 바뀌었을 때만 다시 만든다.
            // 점검 결과와 설정은 바뀔 때마다 새 객체로 교체된다.
            FixInfo fi = eng.CopyFixInfo();
            Settings cfg = app.Cfg;
            if (force || s.EventCount != shownCount || !ReferenceEquals(fi, shownFix) || !ReferenceEquals(cfg, shownCfg))
            {
                List<GuideItem> items = Guide.Build(eng.CopyEvents(), fi, cfg, app.IsAdmin, (DateTime.Now - s.StartTime).TotalHours);
                list.SetItems(items);
                shownCount = s.EventCount;
                shownFix = fi;
                shownCfg = cfg;
                int fixable = items.Where(i => i.Fix != Fixability.No).Sum(i => i.Count);
                SetSubtitle(s.EventCount == 0
                    ? "튈 때마다 이유를 모아서, 무엇을 하면 되는지 쉬운 것부터 정리해요"
                    : "이번 감시의 튐 " + s.EventCount + "회 중 " + fixable + "회는 집에서 손볼 수 있어요 · 통신사 너머는 집에서 못 고쳐요");
            }
        }
    }
}
