using System;
using System.Collections.Generic;
using System.Linq;

namespace PingWatch
{
    // 이번 감시의 튐을 이유별로 묶어 '무엇을 하면 되는지'를 쉬운 것부터 정리한다.
    // 할 일마다 지금 상태(이미 됐는지, 이 앱에서 고칠 수 있는지)를 같이 보여 준다. 통신사 너머는 집에서 못 고치므로 맨 뒤.
    static class Guide
    {
        // watchedHours: 이번 감시를 켜 둔 시간. 짧으면 '몰린 시간대'를 말하지 않는다 (그 시간만 봤으니 몰려 보이는 것이다).
        public static List<GuideItem> Build(SpikeEvent[] events, FixInfo fix, Settings cfg, bool isAdmin, double watchedHours)
        {
            var items = new List<GuideItem>();
            foreach (var g in events.GroupBy(e => e.Kind))
            {
                List<SpikeEvent> list = g.ToList();
                GuideItem it = Make(g.Key, list, fix, cfg, isAdmin);
                it.Kind = g.Key;
                it.Count = list.Count;
                it.Total = events.Length;
                it.Meta = Meta(list, watchedHours);
                items.Add(it);
            }
            return items.OrderBy(i => i.Fix == Fixability.No ? 1 : 0).ThenByDescending(i => i.Count).ToList();
        }

        // 의심 프로그램과 몰린 시간대
        static string Meta(List<SpikeEvent> list, double watchedHours)
        {
            var parts = new List<string>();
            var sus = list.Where(e => e.Suspect.Length > 0).GroupBy(e => e.Suspect, StringComparer.OrdinalIgnoreCase)
                          .OrderByDescending(x => x.Count()).Take(3).Select(x => x.Key + " " + x.Count() + "회").ToList();
            if (sus.Count > 0) parts.Add("의심 프로그램: " + string.Join(", ", sus));
            if (list.Count >= 3 && watchedHours >= 3)
            {
                var hour = list.GroupBy(e => e.Start.Hour).OrderByDescending(x => x.Count()).First();
                // 절반 이상이 한 시간대에 몰렸을 때만 의미가 있다.
                if (hour.Count() * 2 >= list.Count) parts.Add("주로 " + hour.Key + "시대 (" + list.Count + "회 중 " + hour.Count() + "회)");
            }
            return string.Join(" · ", parts);
        }

        static List<string> Suspects(List<SpikeEvent> list)
        {
            return list.Where(e => e.Suspect.Length > 0).GroupBy(e => e.Suspect, StringComparer.OrdinalIgnoreCase)
                       .OrderByDescending(x => x.Count()).Select(x => x.Key).Take(3).ToList();
        }

        const string AskIsp = "'지난 기록' 화면에서 보고서를 만들어 통신사에 AS 요청 (시간대·구간·경로가 정리돼 있어요)";

        // 게임 모드는 직접 켠다. 어디서 켜는지 한마디.
        static string TurnOnHint(bool isAdmin)
        {
            return isAdmin ? "최적화 화면의 '지금 켜기'나 트레이 메뉴" : "관리자로 실행한 뒤 최적화 화면의 '지금 켜기'";
        }

        static GuideItem Make(string kind, List<SpikeEvent> list, FixInfo fix, Settings cfg, bool isAdmin)
        {
            var it = new GuideItem();
            List<GuideStep> s = it.Steps;
            List<string> sus = Suspects(list);
            // 게임 모드를 켜지 않은 채로 튄 적이 있으면 켜라고 안내하고, 전부 켜 둔 채로 튄 것이면 이미 하고 있는 일로 보여 준다.
            bool modeOff = list.Any(e => e.GameMode == null);
            string turnOn = TurnOnHint(isAdmin);
            bool nicPower = fix.PowerKeywords.Count > 0 || fix.PowerMgmtOn;
            bool noRouter = Categories.NoRouter;   // 공유기 없는 연결: 공유기 대신 모뎀·케이블·통신사 회선으로 안내한다

            switch (kind)
            {
                case SpikeKinds.Link:
                    it.Fix = Fixability.Yes;
                    it.Why = "튀는 동안 랜선이나 와이파이 연결 자체가 끊겨 있었어요.";
                    s.Add(new GuideStep(StepState.Todo, "유선이면 랜선을 양쪽 모두 다시 꽂기. 반복되면 랜선" + (noRouter ? "을" : "과 공유기 포트를") + " 바꾸기"));
                    s.Add(new GuideStep(StepState.Todo, "와이파이면 공유기와 가까이서 쓰고 무선 랜카드 드라이버 업데이트"));
                    if (nicPower)
                    {
                        s.Add(new GuideStep(StepState.Todo, "랜카드 절전 끄기 · 지금 켜져 있어요. 최적화 화면 '게임 전 점검'에서 버튼 하나로 (관리자)"));
                        it.OpensOptimize = true;
                    }
                    if (fix.UsbNic) s.Add(new GuideStep(StepState.Todo, "USB 랜 어댑터는 다른 USB 포트에 꽂아 보기 (허브 말고 본체에 직접)"));
                    break;

                case SpikeKinds.Loss:
                    int near = list.Count(e => e.Cat == Category.Local), far = list.Count - near;
                    it.Fix = near > 0 ? Fixability.Yes : list.Any(e => e.Cat != Category.Beyond) ? Fixability.Partly : Fixability.No;
                    it.Why = "핑 숫자는 멀쩡해 보여도 패킷이 띄엄띄엄 빠졌어요. 게임에서는 순간이동하거나 입력이 씹히는 것으로 느껴져요.";
                    if (near > 0)
                        s.Add(new GuideStep(StepState.Todo, "내 PC 가까이에서 빠진 " + near + "번 · 와이파이면 유선으로, 유선이면 랜선과 " + (noRouter ? "모뎀" : "공유기") + " 포트 바꾸기"));
                    if (far > 0)
                    {
                        s.Add(new GuideStep(StepState.Todo, "그 너머에서 빠진 " + far + "번 · 모뎀" + (noRouter ? "을" : "과 공유기를") + " 껐다 켜 보기"));
                        s.Add(new GuideStep(StepState.Todo, "계속되면 " + AskIsp));
                    }
                    break;

                case SpikeKinds.Local:
                    it.Fix = Fixability.Yes;
                    it.Why = noRouter
                        ? "통신사 첫 장비까지의 핑부터 늘었어요. 내 PC의 랜카드, 랜선, 모뎀, 집 회선 중 하나예요."
                        : "공유기까지의 핑부터 늘었어요. 내 PC의 랜카드, 랜선, 공유기 중 하나예요.";
                    if (nicPower)
                    {
                        s.Add(new GuideStep(StepState.Todo, "랜카드 절전 끄기 · 지금 켜져 있어요. 최적화 화면 '게임 전 점검'에서 버튼 하나로 (관리자)"));
                        it.OpensOptimize = true;
                    }
                    else if (fix.PowerRead) s.Add(new GuideStep(StepState.Done, "랜카드 절전은 꺼져 있어요"));
                    else s.Add(new GuideStep(StepState.Info, "랜카드 절전 끄기 (아직 상태를 읽지 못했어요 · 점검 결과 화면에서 확인)"));
                    if (fix.UsbNic) s.Add(new GuideStep(StepState.Todo, "USB 랜 어댑터 대신 메인보드 내장 랜포트 쓰기 (USB는 지연이 들쭉날쭉해요)"));
                    if (noRouter)
                    {
                        s.Add(new GuideStep(StepState.Todo, fix.LinkMbps > 0 && fix.LinkMbps < 1000
                            ? "연결 속도가 " + fix.LinkMbps + "Mbps예요. 랜선을 CAT5e 이상으로 바꾸기"
                            : "랜선 바꾸기 (CAT5e 이상)"));
                        s.Add(new GuideStep(StepState.Todo, "모뎀 껐다 켜기. 계속되면 통신사 회선 문제이니 통신사 AS 요청"));
                        break;
                    }
                    s.Add(new GuideStep(StepState.Todo, fix.LinkMbps > 0 && fix.LinkMbps < 1000
                        ? "연결 속도가 " + fix.LinkMbps + "Mbps예요. 랜선을 CAT5e 이상으로 바꾸거나 공유기 다른 포트에 꽂기"
                        : "랜선 바꾸기 (CAT5e 이상), 공유기 다른 포트에 꽂기"));
                    s.Add(new GuideStep(StepState.Todo, "공유기 껐다 켜기. 계속되면 공유기 펌웨어 업데이트, 5년 넘은 공유기면 교체"));
                    break;

                case SpikeKinds.Wifi:
                    it.Fix = Fixability.Yes;
                    it.Why = noRouter
                        ? "통신사 첫 장비까지의 핑부터 늘었어요. 와이파이 구간에서 생긴 지연이에요."
                        : "공유기까지의 핑부터 늘었어요. 와이파이 구간에서 생긴 지연이에요.";
                    s.Add(new GuideStep(StepState.Todo, "랜선으로 유선 연결 (가장 확실해요)"));
                    if (noRouter)
                    {
                        s.Add(new GuideStep(StepState.Todo, "당장 안 되면 5GHz 와이파이에 연결하고 모뎀과 가까이"));
                        break;
                    }
                    s.Add(new GuideStep(StepState.Todo, "당장 안 되면 5GHz 와이파이에 연결하고 공유기와 가까이"));
                    s.Add(new GuideStep(StepState.Todo, "공유기 채널을 덜 붐비는 것으로 바꾸기"));
                    if (cfg.GamePriority && cfg.Games.Length > 0)
                        s.Add(new GuideStep(StepState.Info, "게임 모드를 켜면 등록한 게임이 보내는 데이터에 우선 표시를 붙여요. 와이파이가 붐빌 때만 도움이 되고 유선만큼 확실하지는 않아요"));
                    break;

                case SpikeKinds.NicError:
                    it.Fix = Fixability.Yes;
                    it.Why = "튈 때 랜카드에 깨진 패킷이 쌓였어요. 랜선이나 랜카드 불량 신호예요.";
                    s.Add(new GuideStep(StepState.Todo, "랜선 바꾸기 (CAT5e 이상)"));
                    if (!noRouter) s.Add(new GuideStep(StepState.Todo, "공유기 다른 포트에 꽂기"));
                    if (fix.UsbNic) s.Add(new GuideStep(StepState.Todo, "USB 랜이면 다른 USB 포트나 메인보드 내장 랜포트로"));
                    s.Add(new GuideStep(StepState.Todo, "랜카드 드라이버 업데이트. 그래도 계속되면 랜카드(또는 USB 랜) 불량이에요"));
                    break;

                case SpikeKinds.Cpu:
                    it.Fix = Fixability.Yes;
                    it.Why = "CPU가 꽉 차서 인터넷 처리까지 늦어졌어요.";
                    s.Add(new GuideStep(StepState.Todo, sus.Count > 0 ? "게임 중엔 " + string.Join(", ", sus) + " 끄기" : "게임 중엔 무거운 프로그램 끄기"));
                    if (!modeOff)
                        s.Add(new GuideStep(StepState.Done, "게임 모드가 무거운 백그라운드 프로그램의 우선순위를 낮추고 있어요"));
                    else
                    {
                        s.Add(new GuideStep(StepState.Todo, "게임할 때 게임 모드를 켜면 무거운 백그라운드 프로그램의 우선순위를 낮춰요 · " + turnOn));
                        it.OpensOptimize = true;
                    }
                    s.Add(new GuideStep(StepState.Info, "게임 자체가 CPU를 다 쓰면 게임의 최대 프레임(FPS 상한)을 걸어 주세요. '버벅임 기록'에서 더 자세히 보여요"));
                    break;

                case SpikeKinds.Upload:
                    it.Fix = Fixability.Yes;
                    it.Why = "이 PC가 업로드로 회선을 채워서 게임 데이터가 줄을 섰어요.";
                    if (!cfg.AutoLimit)
                    {
                        s.Add(new GuideStep(StepState.Todo, "업로드 자동 제한 켜기 · 최적화 화면에서 '업로드 많은 프로그램 자동 제한'을 켜 주세요"));
                        it.OpensOptimize = true;
                    }
                    else if (!modeOff)
                        s.Add(new GuideStep(StepState.Done, "게임 모드가 업로드 많은 프로그램을 자동으로 " + cfg.LimitMbps + "Mbps로 제한하고 있어요"));
                    else
                    {
                        s.Add(new GuideStep(StepState.Todo, "게임할 때 게임 모드를 켜면 업로드 많은 프로그램을 " + cfg.LimitMbps + "Mbps로 제한해요 · " + turnOn));
                        it.OpensOptimize = true;
                    }
                    var never = new HashSet<string>(cfg.NeverLimit.Select(n => System.IO.Path.GetFileNameWithoutExtension(n)), StringComparer.OrdinalIgnoreCase);
                    var limited = new HashSet<string>(cfg.LimitApps.Select(n => System.IO.Path.GetFileNameWithoutExtension(n)), StringComparer.OrdinalIgnoreCase);
                    List<string> toAdd = sus.Where(n => !never.Contains(n) && !limited.Contains(n) && !n.StartsWith("svchost", StringComparison.OrdinalIgnoreCase)).ToList();
                    List<string> stream = sus.Where(n => never.Contains(n)).ToList();
                    if (toAdd.Count > 0)
                    {
                        s.Add(new GuideStep(StepState.Todo, "자주 나온 " + string.Join(", ", toAdd) + "을(를) '항상 제한할 프로그램'에 넣기"));
                        it.OpensOptimize = true;
                    }
                    if (stream.Count > 0)
                        s.Add(new GuideStep(StepState.Todo, string.Join(", ", stream) + "은(는) 방송·음성이라 제한하지 않아요. 방송이면 비트레이트를 회선 업로드 속도의 절반 이하로"));
                    if (fix.DoInternet)
                    {
                        s.Add(new GuideStep(StepState.Todo, "윈도우가 업데이트 파일을 인터넷의 다른 PC로 올리고 있어요. 최적화 화면에서 'LAN만'으로 (관리자)"));
                        it.OpensOptimize = true;
                    }
                    else if (fix.DoRead) s.Add(new GuideStep(StepState.Done, "윈도우 업데이트 파일을 인터넷으로 올리지 않아요"));
                    break;

                case SpikeKinds.Download:
                    it.Fix = Fixability.Yes;
                    it.Why = "이 PC가 다운로드로 회선을 채워서 게임 데이터가 줄을 섰어요.";
                    s.Add(new GuideStep(StepState.Todo, (sus.Count > 0 ? "게임 중엔 " + string.Join(", ", sus) + "의 다운로드 일시정지" : "게임 중엔 다운로드 일시정지") +
                                                        " (Steam·런처는 '게임 중 다운로드 허용' 끄기)"));
                    s.Add(new GuideStep(StepState.Todo, "런처 설정에서 다운로드 속도 제한 걸기"));
                    s.Add(new GuideStep(StepState.Info, noRouter
                        ? "윈도우 기능으로는 다운로드를 제한할 수 없어요. 받는 프로그램에서 직접 속도를 제한해야 해요"
                        : "윈도우 기능으로는 다운로드를 제한할 수 없어요. 꼭 필요하면 공유기 QoS로 이 PC 다운로드 상한을 걸어요"));
                    break;

                case SpikeKinds.Update:
                    it.Fix = Fixability.Yes;
                    it.Why = "윈도우 업데이트가 내려받는 중이었어요.";
                    if (!modeOff) s.Add(new GuideStep(StepState.Done, "게임 모드가 업데이트 다운로드를 5%로 제한하고 있어요"));
                    else
                    {
                        s.Add(new GuideStep(StepState.Todo, "게임할 때 게임 모드를 켜면 업데이트 다운로드를 5%로 제한해요 · " + turnOn));
                        it.OpensOptimize = true;
                    }
                    s.Add(new GuideStep(StepState.Todo, "설정 > Windows 업데이트 > 고급 옵션 > '사용 시간'을 게임하는 시간대로"));
                    s.Add(new GuideStep(StepState.Info, "중요한 경기 전에는 업데이트 일시 중지(1주)도 방법이에요"));
                    break;

                case SpikeKinds.Home:
                    it.Fix = Fixability.Partly;
                    if (noRouter)
                    {
                        it.Why = "이 PC는 조용했는데 통신사 첫 장비 너머부터 늘었어요. 통신사 쪽에서 생긴 지연이에요." +
                                 (list.Any(e => e.Cat == Category.Remote) ? " (통신사 구간을 더 재지 못해서 통신사 망 안인지 그 너머인지는 구분하지 못했어요)" : "");
                        s.Add(new GuideStep(StepState.Todo, "반복되면 모뎀을 껐다 켜고 케이블이 잘 꽂혀 있는지 확인"));
                        s.Add(new GuideStep(StepState.Todo, "그래도 반복되면 " + AskIsp));
                        break;
                    }
                    it.Why = "이 PC는 조용했는데 공유기 너머부터 늘었어요. 같은 집 다른 기기가 회선을 쓰거나, 통신사 회선 문제예요." +
                             (list.Any(e => e.Cat == Category.Remote) ? " (통신사 첫 구간을 못 재서 집 회선인지 그 너머인지는 구분하지 못했어요)" : "");
                    s.Add(new GuideStep(StepState.Todo, "튈 때 집의 다른 기기(PC·폰·TV·콘솔)가 영상·다운로드·업로드 중이었는지 확인"));
                    s.Add(new GuideStep(StepState.Todo, "그랬다면 공유기 QoS로 다른 기기를 제한 (최적화 화면의 '회선 검사'가 넣을 숫자를 알려 줘요)"));
                    s.Add(new GuideStep(StepState.Todo, "아무도 안 쓰는데 반복되면 광랜 단말기(모뎀)와 공유기를 껐다 켜기"));
                    s.Add(new GuideStep(StepState.Todo, "그래도 반복되면 " + AskIsp));
                    it.OpensOptimize = true;
                    break;

                default:   // 통신사 너머
                    it.Fix = Fixability.No;
                    it.Why = "집과 통신사 첫 구간은 멀쩡하고, 그 너머 인터넷 경로에서 늘었어요. 집에서는 고칠 수 없어요.";
                    s.Add(new GuideStep(StepState.Info, "특정 시간대에 몰리면 통신사 쪽 혼잡이에요. 자주 반복되면 " + AskIsp));
                    s.Add(new GuideStep(StepState.Info, "게임에서 서버 지역을 고를 수 있으면 가까운 서버로"));
                    break;
            }
            return it;
        }
    }
}
