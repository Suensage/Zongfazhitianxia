using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Chronicle;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 需求23：金钱外交与战争财政（2026-12-15 用户定，P1 四件 + 军费）。
    ///
    /// ═══ 用户拍板 ═══
    ///   · 范围：P1 四件（赔款 / 求和买和 / 盟友援助 / 赠礼）+ 军费
    ///   · 赔款违约：连续 2 年付不出 → 余款勾销 + 败方对胜方好感 −15
    ///   · 盟友援助：只给 金/粮（不派兵）
    ///   · 赠礼：做（每年自动选对象送金 → 好感 +）
    ///
    /// ═══ 设计原则 ═══
    ///   · 钱 = 城市金库 gold；国家财富 = 各城金库之和；**所有划转都从城市金库真实搬**（不造钱）
    ///   · 抽取时每城留底 GOLD_KEEP=10（不把城抽到停征兵/造不起建筑）
    ///   · 年度一次（滚年触发），顺序：赔款 → 求和 → 盟友援助 → 赠礼 → 军费
    ///   · 与好感度（OpinionSystem）/ 和约（禁宣战）/ 史官（Ext1Chronicle）/ 劫掠（RaidSystem）联动
    ///
    /// ═══ 五项 ═══
    ///   ① 赔款：`Kingdom.lostWar(War)` postfix（战败才触发；和平结束走 madePeace 不触发）
    ///        总额 = clamp(败方国富×25%, 20, 250)，分 3 年；每年从败方各城抽 → 胜方主国；
    ///        连续 2 年付不出 → 余款勾销 + 胜方对败方好感 −15；付清 → +5；战后和约 5 年
    ///   ② 求和：年度对每场战争（非总战、≥2 年）评估；较弱方（战力 ≤ 对方 60%）或久战（≥6 年）请和；
    ///        和议金 = clamp(战力优势×30, 10, 150)（久战只 10）；接受条件：战 ≥5 年 / 和议金 ≥ 对方国富 10% / 对方金库 <50
    ///        → endWar(Peace) + 双方全体和约 5 年；拒绝 → 继续打
    ///   ③ 盟友援助：同盟必援；关系「亲密」60% 概率援；B 在打仗 → 军援（金 10%≤100 + 缺粮时粮 5%）；
    ///        B 缺粮/繁荣<35 → 经济援助（金 5%≤60 + 粮 10%）；B 被劫掠 → 慰问金（金 3%≤30）；
    ///        受援国对援助国好感 +8（慰问 +5）；援助国每年对外援助 ≤ 国富 20%
    ///   ④ 赠礼：每年每国 1 次，送给 中立及以下 最差关系的非交战国；
    ///        金额 min(国富×5%, 50)（冷淡/敌视上限 80）；好感 +4+金额/10（封顶 10），同一对每年 ×0.7 递减
    ///   ⑤ 军费：战时每年 战士数 × 0.5 gold（可抽到 0）；不够 → 每缺 5 gold 逃兵 1 人
    ///
    /// ═══ 数据（kingdom.data 动态键）═══
    ///   赔款（败方）：ext1_rep_to (long) / ext1_rep_left / ext1_rep_yearly / ext1_rep_miss / ext1_rep_next
    ///   和约：ext1_truce_&lt;对方id&gt; = 到期年（双方都写）
    ///   赠礼：ext1_gift_&lt;对方id&gt; = 最近赠礼年；ext1_gift_n_&lt;对方id&gt; = 已赠次数（递减用）
    ///
    /// ═══ 日志 ═══ `Money:` / `MoneyDiag:`；史官：赔款(w)、求和(w)、援助(w)、赠礼(law)
    /// </summary>
    internal static class MoneyDiplomacySystem
    {
        public static bool Enabled = true;

        // ═══════════ 参数 ═══════════

        // ① 赔款
        public const float REP_RATIO = 0.25f;
        public const int REP_MIN = 20;
        public const int REP_MAX = 250;
        public const int REP_YEARS = 3;
        public const int REP_DEFAULT_MISS = 2;
        public const int REP_DEFAULT_OPINION = -15;
        public const int REP_PAID_OPINION = 5;

        /// <summary>抽金时每城留底。</summary>
        public const int GOLD_KEEP = 10;
        /// <summary>战后/求和 和约年数（期内双方禁止互相宣战）。</summary>
        public const int TRUCE_YEARS = 3;   // 2026-12-16：和约 5→3 年（配合联盟稳定度，让世界重新流动）

        // ② 求和
        public const int PEACE_MIN_YEARS = 2;
        public const int PEACE_LONG_YEARS = 6;
        public const int PEACE_ACCEPT_YEARS = 5;
        public const int PEACE_OFFER_MIN = 10;
        public const int PEACE_OFFER_MAX = 150;
        public const float PEACE_OFFER_PER_RATIO = 30f;

        // ③ 盟友援助（2026-12-15 调整：冷却 3 年 / 每年最多 2 家 / 好感递减 / 门槛加严 / 金额下限 10）
        public const float AID_WAR_GOLD_RATIO = 0.10f;
        public const int AID_WAR_GOLD_MAX = 100;
        public const float AID_NEED_GOLD_RATIO = 0.05f;
        public const int AID_NEED_GOLD_MAX = 60;
        public const float AID_RAID_GOLD_RATIO = 0.03f;
        public const int AID_RAID_GOLD_MAX = 30;
        public const float AID_FOOD_RATIO = 0.10f;
        public const float AID_CAP_RATIO = 0.20f;
        public const float AID_CLOSE_CHANCE = 0.60f;
        public const int AID_OPINION = 3;        // 2026-12-16 调低：援助好感 8→3（军援）
        public const int AID_OPINION_RAID = 2;   // 慰问 5→2
        /// <summary>经济援助（缺粮/贫困）基础好感 6→2。</summary>
        public const int AID_OPINION_NEED = 2;
        /// <summary>同一对（援助国→受援国）两次援助的最小间隔（年）。</summary>
        public const int AID_COOLDOWN_YEARS = 3;
        /// <summary>援助国每年最多援助几家。</summary>
        public const int AID_MAX_PER_YEAR = 2;
        /// <summary>「缺粮」判定：食物 &lt; 人口 × 此比例（原来用目标 pop×3 当缺粮，常年成立 → 刷屏）。</summary>
        public const float AID_HUNGRY_POP_RATIO = 1.0f;
        /// <summary>「贫困」判定：平均繁荣 &lt; 此值。</summary>
        public const int AID_LOW_PROSPERITY = 30;
        /// <summary>单次援助金下限。</summary>
        public const int AID_MIN_GOLD = 10;
        /// <summary>同一对反复援助的好感递减底数（同赠礼）。</summary>
        public const float AID_OPINION_DECAY = 0.7f;

        // ④ 赠礼
        public const float GIFT_RATIO = 0.05f;
        public const int GIFT_MAX = 50;
        public const int GIFT_MAX_HOSTILE = 80;
        public const int GIFT_MIN = 5;
        public const float GIFT_DECAY = 0.7f;

        // ⑤ 军费（2026-12-15 调整：0.5 → 0.25/战士，并加封顶：≤ 国富 20%（保底 20））
        public const float WAR_FEE_PER_WARRIOR = 0.25f;
        public const int WAR_FEE_DESERT_PER_GOLD = 5;
        /// <summary>军费封顶：不超过国富的此比例。</summary>
        public const float WAR_FEE_WEALTH_CAP_RATIO = 0.20f;
        /// <summary>军费封顶保底值（穷国也能收一点，避免完全不痛）。</summary>
        public const int WAR_FEE_MIN_CAP = 20;

        // ═══════════ 键 ═══════════
        public const string KeyRepTo = "ext1_rep_to";
        public const string KeyRepLeft = "ext1_rep_left";
        public const string KeyRepYearly = "ext1_rep_yearly";
        public const string KeyRepMiss = "ext1_rep_miss";
        public const string KeyRepNext = "ext1_rep_next";
        public const string KeyTruce = "ext1_truce_";
        public const string KeyGift = "ext1_gift_";
        public const string KeyGiftN = "ext1_gift_n_";
        public const string KeyAid = "ext1_aid_";
        public const string KeyAidN = "ext1_aid_n_";
        public const string KeyDefectChron = "ext1_war_defect_chron";   // 逃兵入史限流（上次记史年）
        public const string KeyEconProsperity = "ext1_econ_prosperity";

        // ═══════════ 统计 ═══════════
        public static int ReparationsCount, ReparationsPaid, ReparationsCleared, ReparationsDefaulted;
        public static int PeaceOffersAccepted, PeaceOffersRejected, PeaceGold;
        public static int AidEvents, Gifts, GiftGold;
        public static int WarCost, Deserters, BlockedWars;

        // ═══════════ 状态 ═══════════
        private static bool _patched;
        private static int _year = int.MinValue;
        private static int _worldSeed = int.MinValue;
        private static readonly HashSet<long> _raided = new HashSet<long>();
        private static readonly Dictionary<long, int> _lastRejectLog = new Dictionary<long, int>();

        public static void Reset()
        {
            _year = int.MinValue;
            _worldSeed = int.MinValue;
            ReparationsCount = ReparationsPaid = ReparationsCleared = ReparationsDefaulted = 0;
            PeaceOffersAccepted = PeaceOffersRejected = PeaceGold = 0;
            AidEvents = Gifts = GiftGold = 0;
            WarCost = Deserters = BlockedWars = 0;
            _raided.Clear();
            _lastRejectLog.Clear();
        }

        public static string Stat()
        {
            return $"赔款 {ReparationsCount} 笔/已付 {ReparationsPaid} gold/违约 {ReparationsDefaulted}；" +
                   $"求和 成 {PeaceOffersAccepted}/拒 {PeaceOffersRejected}（和议金 {PeaceGold}）；" +
                   $"援助 {AidEvents} 次；赠礼 {Gifts} 次/{GiftGold} gold；军费 {WarCost}，逃兵 {Deserters}；和约拦战 {BlockedWars}";
        }

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ① 战败赔款：Kingdom.lostWar(War) postfix
            try
            {
                MethodInfo m = typeof(Kingdom).GetMethod("lostWar",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new Type[] { typeof(War) }, null);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(MoneyDiplomacySystem), nameof(OnLostWar)));
                    ExtLog.Info("Money: 已挂 Kingdom.lostWar(War)（战败赔款 + 战后和约）");
                }
                else ExtLog.Warn("Money: 未找到 Kingdom.lostWar(War)");
            }
            catch (Exception e) { ExtLog.Warn("Money: lostWar 挂载失败 " + e.Message); }

            // ② 和约期禁宣战：DiplomacyManager.startWar prefix
            try
            {
                MethodInfo m = typeof(DiplomacyManager).GetMethod("startWar",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(MoneyDiplomacySystem), nameof(StartWarTrucePrefix)));
                    ExtLog.Info("Money: 已挂 DiplomacyManager.startWar（和约期内禁止宣战）");
                }
                else ExtLog.Warn("Money: 未找到 DiplomacyManager.startWar");
            }
            catch (Exception e) { ExtLog.Warn("Money: startWar 挂载失败 " + e.Message); }

            _patched = true;
        }

        // ═══════════ 劫掠记录（供慰问金用） ═══════════

        public static void NoteRaid(Kingdom pRaider, Kingdom pVictim)
        {
            try
            {
                if (pVictim != null && pVictim.data != null) _raided.Add(pVictim.getID());
            }
            catch { }
        }

        // ═══════════ 年度入口 ═══════════

        public static void Tick()
        {
            if (!Enabled) return;

            try
            {
                if (World.world == null || World.world.kingdoms == null) return;

                int seed = 0;
                try { seed = MapBox.current_world_seed_id; } catch { }
                if (seed != _worldSeed)
                {
                    _worldSeed = seed;
                    _year = int.MinValue;
                }

                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (year == _year) return;
                _year = year;
                if (year <= 0) return;

                PerfProbe.Run("Money.DiagWars", () => { DiagWars(); }, "Money.DiagWars: ");
                PerfProbe.Run("Money.Reparations", () => { TickReparations(year); }, "Money.TickReparations: ");
                PerfProbe.Run("Money.PeaceOffers", () => { TickPeaceOffers(year); }, "Money.TickPeaceOffers: ");
                PerfProbe.Run("Money.Aid", () => { TickAid(year); }, "Money.TickAid: ");
                PerfProbe.Run("Money.Gifts", () => { TickGifts(year); }, "Money.TickGifts: ");
                PerfProbe.Run("Money.WarCost", () => { TickWarCost(year); }, "Money.TickWarCost: ");

                _raided.Clear();

                ExtLog.Info($"MoneyDiag: {year} 年 —— {Stat()}");
            }
            catch (Exception e)
            {
                ExtLog.Debug("Money.Tick: " + e.Message);
            }
        }

        // ═══════════ ① 赔款：战败触发 ═══════════

        private static void OnLostWar(Kingdom __instance, War __0)
        {
            try
            {
                if (!Enabled || __instance == null || __instance.data == null || __0 == null) return;
                if (!Alive(__instance)) return;                 // 亡国不赔
                if (ValidCities(__instance).Count == 0) return;  // 已无城 → 不赔

                bool isAtt = false;
                try { isAtt = __0.isAttacker(__instance); } catch { }
                var opp = Side(__0, !isAtt);
                if (opp.Count == 0) return;

                Kingdom winner = null;
                try { winner = isAtt ? __0.getMainDefender() : __0.getMainAttacker(); } catch { }
                if (winner == null || ReferenceEquals(winner, __instance) || !Alive(winner) || !opp.Contains(winner))
                    winner = Strongest(opp);
                if (winner == null || ReferenceEquals(winner, __instance)) return;

                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }

                // 战后和约：败方 与 对方全体 停战 N 年
                for (int i = 0; i < opp.Count; i++) WriteTruce(__instance, opp[i], year + TRUCE_YEARS);

                // 赔款：总额 = clamp(国富×25%, 20, 250)，分 3 年
                int wealth = GoldOf(__instance);
                int total = Mathf.RoundToInt(wealth * REP_RATIO);
                if (total < REP_MIN) total = REP_MIN;
                if (total > REP_MAX) total = REP_MAX;

                int oldLeft = 0;
                try { __instance.data.get(KeyRepLeft, out oldLeft, 0); } catch { }
                int left = oldLeft + total;
                int yearly = (left + REP_YEARS - 1) / REP_YEARS;

                try { __instance.data.set(KeyRepTo, winner.getID()); } catch { }
                try { __instance.data.set(KeyRepLeft, left); } catch { }
                try { __instance.data.set(KeyRepYearly, yearly); } catch { }
                try { __instance.data.set(KeyRepMiss, 0); } catch { }
                try { __instance.data.set(KeyRepNext, year + 1); } catch { }

                ReparationsCount++;

                ExtLog.Info($"Money: [{__instance.name}] 战败 → 向 [{winner.name}] 赔款 {total} gold" +
                            $"（国富 {wealth}×25%；合计 {left}，分 {REP_YEARS} 年，每年约 {yearly}；和约至 {year + TRUCE_YEARS} 年）");
                try { Ext1Chronicle.Log(__instance, "war", $"败于{winner.name}，输金{CnNum(total)}。"); } catch { }
                try { Ext1Chronicle.RecordDiplomacy(__instance, "Reparations", $"{__instance.name}败于{winner.name}，赔金{CnNum(total)}，和约{TRUCE_YEARS}年。", winner); } catch { }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Money.OnLostWar: " + e.Message);
            }
        }

        private static void ClearReparation(Kingdom k)
        {
            try { k.data.set(KeyRepLeft, 0); } catch { }
            try { k.data.set(KeyRepTo, 0L); } catch { }
            try { k.data.set(KeyRepYearly, 0); } catch { }
            try { k.data.set(KeyRepMiss, 0); } catch { }
            try { k.data.set(KeyRepNext, 0); } catch { }
        }

        private static void TickReparations(int pYear)
        {
            var kings = Kings();
            for (int i = 0; i < kings.Count; i++)
            {
                Kingdom k = kings[i];
                int left = 0;
                try { k.data.get(KeyRepLeft, out left, 0); } catch { }
                if (left <= 0) continue;

                int next = 0;
                try { k.data.get(KeyRepNext, out next, 0); } catch { }
                if (next > pYear) continue;

                long toId = 0L;
                try { k.data.get(KeyRepTo, out toId, 0L); } catch { }
                Kingdom to = FindKingdom(toId);
                if (to == null || ReferenceEquals(to, k))
                {
                    ClearReparation(k);
                    ExtLog.Info($"Money: [{k.name}] 赔款对象已不存在 → 余款 {left} 勾销");
                    continue;
                }

                int yearly = 0;
                try { k.data.get(KeyRepYearly, out yearly, 0); } catch { }
                if (yearly <= 0) yearly = Math.Max(1, (left + REP_YEARS - 1) / REP_YEARS);
                int pay = Math.Min(yearly, left);

                int shortfall;
                int moved = TransferGold(k, to, pay, GOLD_KEEP, out shortfall);
                left -= moved;
                ReparationsPaid += moved;

                if (left <= 0)
                {
                    ClearReparation(k);
                    ReparationsCleared++;
                    try { OpinionSystem.AddDelta(to, k, REP_PAID_OPINION, "赔款付清", false); } catch { }
                    ExtLog.Info($"Money: [{k.name}] 赔款付清（本次 {moved} gold → [{to.name}]）→ 胜方对败方好感 +{REP_PAID_OPINION}");
                    continue;
                }

                if (moved < pay)
                {
                    int miss = 0;
                    try { k.data.get(KeyRepMiss, out miss, 0); } catch { }
                    miss++;
                    try { k.data.set(KeyRepMiss, miss); } catch { }

                    if (miss >= REP_DEFAULT_MISS)
                    {
                        int rest = left;
                        ClearReparation(k);
                        ReparationsDefaulted++;
                        try { OpinionSystem.AddDelta(to, k, REP_DEFAULT_OPINION, "赔款违约", false); } catch { }
                        ExtLog.Info($"Money: [{k.name}] 赔款违约（连续 {miss} 年付不出）→ 余款 {rest} 勾销，[{to.name}] 对 [{k.name}] 好感 {REP_DEFAULT_OPINION}");
                        try { Ext1Chronicle.Log(k, "war", $"赔款不继，余金{CnNum(rest)}勾销，两国构怨。"); } catch { }
                        try { Ext1Chronicle.RecordDiplomacy(k, "Reparations", $"{k.name}赔款不继，余金{CnNum(rest)}勾销，{to.name}由是构怨。", to); } catch { }
                    }
                    else
                    {
                        ExtLog.Info($"Money: [{k.name}] 赔款不足（应付 {pay}，实付 {moved}，缺 {pay - moved}）→ 宽限 1 年（违约 {miss} 次）");
                    }
                }
                else
                {
                    try { k.data.set(KeyRepMiss, 0); } catch { }
                    ExtLog.Info($"Money: [{k.name}] 赔款 {moved} gold → [{to.name}]（剩余 {left}）");
                }

                try { k.data.set(KeyRepLeft, left); } catch { }
                try { k.data.set(KeyRepNext, pYear + 1); } catch { }
            }
        }

        // ═══════════ ② 求和 / 买和 ═══════════

        private static void TickPeaceOffers(int pYear)
        {
            var wars = ActiveWarList();

            for (int wi = 0; wi < wars.Count; wi++)
            {
                War w = wars[wi];
                try
                {
                    if (w == null || w.hasEnded() || w.isTotalWar()) continue;

                    int age = 0;
                    try { age = w.getAge(); } catch { }
                    if (age < PEACE_MIN_YEARS) continue;

                    var attackers = Side(w, true);
                    var defenders = Side(w, false);
                    if (attackers.Count == 0 || defenders.Count == 0) continue;

                    float powA = SidePower(attackers);
                    float powD = SidePower(defenders);
                    bool done = false;

                    for (int side = 0; side < 2 && !done; side++)
                    {
                        var mine = side == 0 ? attackers : defenders;
                        var opp = side == 0 ? defenders : attackers;
                        float oppPow = side == 0 ? powD : powA;

                        for (int i = 0; i < mine.Count && !done; i++)
                        {
                            Kingdom k = mine[i];
                            if (!Alive(k)) continue;
                            try { if (StateKindSystem.GetKind(k) == StateKind.Colony) continue; } catch { }   // 殖民地不主动求和

                            float kPow = PowerOf(k);
                            bool weak = kPow <= oppPow * 0.6f;
                            bool longWar = age >= PEACE_LONG_YEARS;
                            if (!weak && !longWar) continue;

                            Kingdom target = null;
                            try { target = side == 0 ? w.getMainDefender() : w.getMainAttacker(); } catch { }
                            if (target == null || ReferenceEquals(target, k) || !Alive(target) || !opp.Contains(target))
                                target = Strongest(opp);
                            if (target == null || ReferenceEquals(target, k)) continue;

                            int offer;
                            if (longWar)
                            {
                                offer = PEACE_OFFER_MIN;
                            }
                            else
                            {
                                float ratio = (oppPow - kPow) / Math.Max(1f, kPow);
                                offer = Mathf.RoundToInt(ratio * PEACE_OFFER_PER_RATIO);
                                if (offer < PEACE_OFFER_MIN) offer = PEACE_OFFER_MIN;
                                if (offer > PEACE_OFFER_MAX) offer = PEACE_OFFER_MAX;
                            }

                            int available = GoldAvailable(k, GOLD_KEEP);
                            int willPay = Math.Min(offer, available);
                            int targetWealth = GoldOf(target);

                            bool accept = (age >= PEACE_ACCEPT_YEARS)
                                       || (willPay >= (int)(targetWealth * 0.10f))
                                       || (targetWealth < 50);

                            if (!accept)
                            {
                                PeaceOffersRejected++;
                                long wid = 0; try { wid = w.getID(); } catch { }
                                int last = 0; try { _lastRejectLog.TryGetValue(wid, out last); } catch { }
                                if (pYear - last >= 2)
                                {
                                    try { _lastRejectLog[wid] = pYear; } catch { }
                                    ExtLog.Info($"Money: [{k.name}] 请和于 [{target.name}] 被拒（战 {age} 年；和议金 {willPay}/{offer}）");
                                }
                                continue;
                            }

                            // 求和 = 赔款买和（2026-12-15 用户定：赔款接到求和上）：
                            //   赔款总额 = clamp(请和国国富×25%, 20, 250)（与战败赔款同口径，且不小于和议金）；
                            //   首期 = 总额/3 立即付（有多少付多少），余款走赔款分期（ext1_rep_*）→ 每年 TickReparations 收；
                            //   付不出 → 违约勾销 + 好感 −15（原有逻辑）。
                            int wealthK = GoldOf(k);
                            int total = Mathf.RoundToInt(wealthK * REP_RATIO);
                            if (total < REP_MIN) total = REP_MIN;
                            if (total > REP_MAX) total = REP_MAX;
                            if (total < offer) total = offer;

                            int first = (total + REP_YEARS - 1) / REP_YEARS;
                            int avail = GoldAvailable(k, GOLD_KEEP);
                            int payNow = Math.Min(first, avail);

                            int shortfall;
                            int paid = payNow > 0 ? TransferGold(k, target, payNow, GOLD_KEEP, out shortfall) : 0;
                            PeaceGold += paid;

                            int left = total - paid;
                            if (left > 0)
                            {
                                // 叠加到已有赔款上
                                int oldLeft = 0;
                                try { k.data.get(KeyRepLeft, out oldLeft, 0); } catch { }
                                left += oldLeft;
                                try { k.data.set(KeyRepTo, target.getID()); } catch { }
                                try { k.data.set(KeyRepLeft, left); } catch { }
                                try { k.data.set(KeyRepYearly, first); } catch { }
                                try { k.data.set(KeyRepMiss, 0); } catch { }
                                try { k.data.set(KeyRepNext, pYear + 1); } catch { }
                                ReparationsCount++;
                            }

                            // 和约：双方全体停战 N 年
                            for (int a = 0; a < attackers.Count; a++)
                                for (int d = 0; d < defenders.Count; d++)
                                    WriteTruce(attackers[a], defenders[d], pYear + TRUCE_YEARS);

                            string kn = k.name;
                            string tn = target.name;

                            try { World.world.wars.endWar(w, WarWinner.Peace); }
                            catch (Exception e) { ExtLog.Debug("Money.endWar: " + e.Message); }

                            PeaceOffersAccepted++;
                            if (left > 0)
                            {
                                ExtLog.Info($"Money: [{kn}] 请和于 [{tn}]：赔款总额 {total}（首期 {paid}，余 {left} 分 {(REP_YEARS - 1)} 年 → 每年约 {first}；战 {age} 年）→ [{tn}] 许和；和约至 {pYear + TRUCE_YEARS} 年");
                            }
                            else
                            {
                                ExtLog.Info($"Money: [{kn}] 请和于 [{tn}]：赔款 {total}（首期一次付清 → {paid}；战 {age} 年）→ [{tn}] 许和；和约至 {pYear + TRUCE_YEARS} 年");
                            }
                            try { Ext1Chronicle.Log(k, "war", $"{kn}请成于{tn}，输金{CnNum(total)}，许之，和约{TRUCE_YEARS}年。"); } catch { }
                            try { Ext1Chronicle.RecordDiplomacy(k, "PeaceTreaty", $"{kn}请成于{tn}，输金{CnNum(total)}，和约{TRUCE_YEARS}年。", target); } catch { }
                            done = true;
                        }
                    }
                }
                catch (Exception e)
                {
                    ExtLog.Debug("Money.TickPeaceOffers.war: " + e.Message);
                }
            }
        }

        // ═══════════ ③ 盟友援助 ═══════════

        private static void TickAid(int pYear)
        {
            var kings = Kings();
            var aidSpent = new Dictionary<long, int>();

            for (int i = 0; i < kings.Count; i++)
            {
                Kingdom a = kings[i];
                if (!Alive(a) || ValidCities(a).Count == 0) continue;
                int aWealth = GoldOf(a);
                if (aWealth < 20) continue;
                int aFood = FoodOf(a);

                int recipients = 0;

                for (int j = 0; j < kings.Count && recipients < AID_MAX_PER_YEAR; j++)
                {
                    Kingdom b = kings[j];
                    if (ReferenceEquals(b, a) || !Alive(b) || ValidCities(b).Count == 0) continue;
                    try { if (a.isInWarWith(b)) continue; } catch { }

                    bool ally = false;
                    try { ally = OpinionSystem.IsAlly(a, b); } catch { }
                    bool close = false;
                    if (!ally)
                    {
                        try { close = OpinionSystem.GetState(a, b) == RelationState.Close; } catch { }
                    }
                    if (!ally && !close) continue;

                    // 冷却：同一对 3 年内不再援助（防刷屏/刷好感）
                    int lastAid = 0;
                    try { a.data.get(KeyAid + b.getID(), out lastAid, 0); } catch { }
                    if (lastAid > 0 && pYear - lastAid < AID_COOLDOWN_YEARS) continue;

                    bool bWar = false; try { bWar = AtWar(b); } catch { }
                    bool bHungry = FoodOf(b) < PopOf(b) * AID_HUNGRY_POP_RATIO;   // 真缺粮（食物 < 人口）
                    bool bLow = ProsperityOf(b) < AID_LOW_PROSPERITY;
                    bool bRaided = _raided.Contains(b.getID());

                    string kind = null;
                    if (bWar) kind = "war";
                    else if (bHungry || bLow) kind = "need";
                    else if (bRaided) kind = "raid";
                    if (kind == null) continue;

                    if (!ally && UnityEngine.Random.value > AID_CLOSE_CHANCE) continue;

                    int wantGold = 0, wantFood = 0;
                    if (kind == "war")
                    {
                        wantGold = Mathf.RoundToInt(aWealth * AID_WAR_GOLD_RATIO);
                        if (wantGold > AID_WAR_GOLD_MAX) wantGold = AID_WAR_GOLD_MAX;
                        if (bHungry) wantFood = Math.Min(FoodNeed(b), Mathf.RoundToInt(aFood * AID_FOOD_RATIO));
                    }
                    else if (kind == "need")
                    {
                        wantGold = Mathf.RoundToInt(aWealth * AID_NEED_GOLD_RATIO);
                        if (wantGold > AID_NEED_GOLD_MAX) wantGold = AID_NEED_GOLD_MAX;
                        wantFood = Math.Min(FoodNeed(b), Mathf.Max(1, (int)(aFood * AID_FOOD_RATIO)));
                    }
                    else
                    {
                        wantGold = Mathf.RoundToInt(aWealth * AID_RAID_GOLD_RATIO);
                        if (wantGold > AID_RAID_GOLD_MAX) wantGold = AID_RAID_GOLD_MAX;
                    }
                    if (wantGold < AID_MIN_GOLD) wantGold = AID_MIN_GOLD;

                    // 年度援助总上限：≤ 国富 20%
                    int already = 0;
                    try { aidSpent.TryGetValue(a.getID(), out already); } catch { }
                    int cap = Mathf.RoundToInt(aWealth * AID_CAP_RATIO);
                    if (already + wantGold > cap) wantGold = Math.Max(0, cap - already);
                    if (wantGold <= 0 && wantFood <= 0) continue;

                    int shortfall;
                    int paidGold = wantGold > 0 ? TransferGold(a, b, wantGold, GOLD_KEEP, out shortfall) : 0;
                    int paidFood = wantFood > 0 ? TransferFood(a, b, wantFood) : 0;
                    if (paidGold <= 0 && paidFood <= 0) continue;

                    try { aidSpent[a.getID()] = already + paidGold; } catch { }
                    recipients++;

                    // 好感：同类援助每对递减（×0.7^次数），防好感膨胀
                    int n = 0;
                    try { a.data.get(KeyAidN + b.getID(), out n, 0); } catch { }
                    int baseDelta = kind == "war" ? AID_OPINION : kind == "need" ? AID_OPINION_NEED : AID_OPINION_RAID;
                    double mult = Math.Pow(AID_OPINION_DECAY, Math.Min(n, 5));
                    int delta = (int)Math.Round(baseDelta * mult);
                    if (delta < 1) delta = 1;

                    try { a.data.set(KeyAid + b.getID(), pYear); } catch { }
                    try { a.data.set(KeyAidN + b.getID(), n + 1); } catch { }
                    try { OpinionSystem.AddDelta(a, b, delta, kind == "war" ? "军援" : "援助", false); } catch { }
                    try { AllianceStability.NoteTie(a, b); } catch { }
                    AidEvents++;

                    string label = kind == "war" ? "军援盟友" : kind == "need" ? "援助盟国" : "慰问盟友";
                    string foodTxt = paidFood > 0 ? $"，粮 {paidFood}" : "";
                    ExtLog.Info($"Money: [{a.name}] {label} [{b.name}]：金 {paidGold}{foodTxt}（好感 +{delta}；今年第 {n + 1} 次）");
                    try { Ext1Chronicle.Log(a, "war", $"以金{CnNum(paidGold)}{(paidFood > 0 ? "、粮" + CnNum(paidFood) : "")}助{b.name}。"); } catch { }
                }
            }
        }

        // ═══════════ ④ 赠礼 / 贿赂 ═══════════

        private static void TickGifts(int pYear)
        {
            var kings = Kings();

            for (int i = 0; i < kings.Count; i++)
            {
                Kingdom a = kings[i];
                if (!Alive(a) || ValidCities(a).Count == 0) continue;
                int aWealth = GoldOf(a);
                if (aWealth < 15) continue;

                Kingdom best = null;
                int bestScore = -1;
                RelationState bestState = RelationState.Neutral;

                for (int j = 0; j < kings.Count; j++)
                {
                    Kingdom b = kings[j];
                    if (ReferenceEquals(b, a) || !Alive(b) || ValidCities(b).Count == 0) continue;
                    try { if (a.isInWarWith(b)) continue; } catch { }
                    bool sameAlliance = false;
                    try { sameAlliance = OpinionSystem.IsAlly(a, b); } catch { }
                    if (sameAlliance) continue;

                    int last = 0;
                    try { a.data.get(KeyGift + b.getID(), out last, 0); } catch { }
                    if (last >= pYear) continue;

                    RelationState st = RelationState.Neutral;
                    try { st = OpinionSystem.GetState(a, b); } catch { }

                    int score = st == RelationState.Hostile ? 4
                              : st == RelationState.Tense ? 3
                              : st == RelationState.Neutral ? 2 : 0;
                    if (score <= 0) continue;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = b;
                        bestState = st;
                    }
                }
                if (best == null) continue;

                bool hostile = bestState == RelationState.Hostile || bestState == RelationState.Tense;
                int cap = hostile ? GIFT_MAX_HOSTILE : GIFT_MAX;
                int want = Mathf.RoundToInt(aWealth * GIFT_RATIO);
                if (want > cap) want = cap;
                if (want < GIFT_MIN) want = GIFT_MIN;

                int available = GoldAvailable(a, GOLD_KEEP);
                int willPay = Math.Min(want, available);
                if (willPay < GIFT_MIN) continue;

                int shortfall;
                int paid = TransferGold(a, best, willPay, GOLD_KEEP, out shortfall);
                if (paid < GIFT_MIN) continue;

                int n = 0;
                try { a.data.get(KeyGiftN + best.getID(), out n, 0); } catch { }
                int delta = 2 + paid / 20;   // 2026-12-16 调低：赠礼好感 4+金/10 → 2+金/20（上限 10→6）
                if (delta > 6) delta = 6;
                double mult = Math.Pow(GIFT_DECAY, Math.Min(n, 5));
                delta = (int)Math.Round(delta * mult);
                if (delta < 1) delta = 1;

                try { a.data.set(KeyGift + best.getID(), pYear); } catch { }
                try { a.data.set(KeyGiftN + best.getID(), n + 1); } catch { }
                try { OpinionSystem.AddDelta(a, best, delta, "赠礼", false); } catch { }
                try { AllianceStability.NoteTie(a, best); } catch { }

                Gifts++;
                GiftGold += paid;

                ExtLog.Info($"Money: [{a.name}] 献金 {paid} 于 [{best.name}]（关系 {OpinionSystem.Label(bestState)} → 好感 +{delta}；今年第 {n + 1} 次）");
                if (hostile)
                {
                    try { Ext1Chronicle.Log(a, "law", $"献金{CnNum(paid)}于{best.name}以修好。"); } catch { }
                }
            }
        }

        // ═══════════ ⑤ 战争开销（军费） ═══════════

        private static void TickWarCost(int pYear)
        {
            var kings = Kings();
            for (int i = 0; i < kings.Count; i++)
            {
                Kingdom k = kings[i];
                if (!Alive(k)) continue;
                if (!AtWar(k)) continue;

                int warriors = WarriorsOf(k);
                if (warriors <= 0) continue;

                int fee = (int)Math.Ceiling(warriors * WAR_FEE_PER_WARRIOR);
                if (fee <= 0) continue;

                // 封顶：军费 ≤ 国富 20%（保底 20）→ 不会一次把金库抽干（2026-12-15 调整）
                int wealthNow = GoldOf(k);
                int feeCap = Math.Max(WAR_FEE_MIN_CAP, Mathf.RoundToInt(wealthNow * WAR_FEE_WEALTH_CAP_RATIO));
                if (fee > feeCap) fee = feeCap;

                int taken = TakeGold(k, fee, 0);
                WarCost += taken;

                if (taken < fee)
                {
                    int shortfall = fee - taken;
                    int deserters = shortfall / WAR_FEE_DESERT_PER_GOLD;
                    int maxDesert = Math.Max(0, warriors / 3);
                    if (deserters > maxDesert) deserters = maxDesert;
                    int defected = DemoteWarriors(k, deserters);
                    Deserters += defected;
                    ExtLog.Info($"Money: [{k.name}] 军费 {fee} gold（战士 {warriors} 人）→ 只扣到 {taken}（缺 {shortfall}）→ 逃兵 {defected} 人");
                    if (defected > 0)
                    {
                        int lastChron = 0;
                        try { k.data.get(KeyDefectChron, out lastChron, 0); } catch { }
                        if (pYear - lastChron >= 3)
                        {
                            try { k.data.set(KeyDefectChron, pYear); } catch { }
                            try { Ext1Chronicle.Log(k, "war", $"军费不继，兵逃{CnNum(defected)}人。"); } catch { }
                        }
                    }
                }
                else if (taken > 0)
                {
                    ExtLog.Info($"Money: [{k.name}] 军费 {taken} gold（战士 {warriors} 人，金库划出）");
                }
            }
        }

        private static int DemoteWarriors(Kingdom k, int pCount)
        {
            int done = 0;
            if (k == null || pCount <= 0) return 0;
            try
            {
                var cs = ValidCities(k);
                var cands = new List<Actor>();
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    try
                    {
                        foreach (Actor a in c.getUnits())
                        {
                            if (a == null || !a.isAlive()) continue;
                            try { if (a.asset != null && a.asset.is_boat) continue; } catch { }
                            if (!a.isWarrior()) continue;
                            if (k.king != null && ReferenceEquals(a, k.king)) continue;
                            if (c.leader != null && ReferenceEquals(a, c.leader)) continue;
                            cands.Add(a);
                        }
                    }
                    catch { }
                }

                for (int i = 0; i < cands.Count && done < pCount; i++)
                {
                    try
                    {
                        cands[i].stopBeingWarrior();
                        done++;
                    }
                    catch { }
                }
            }
            catch { }
            return done;
        }

        // ═══════════ 和约期禁宣战 ═══════════

        private static bool StartWarTrucePrefix(Kingdom __0, Kingdom __1)
        {
            try
            {
                if (!Enabled) return true;
                Kingdom a = __0;
                Kingdom b = __1;
                if (a == null || b == null || a.data == null || b.data == null || ReferenceEquals(a, b)) return true;

                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (year <= 0) return true;

                int ua = 0, ub = 0;
                try { a.data.get(KeyTruce + b.getID(), out ua, 0); } catch { }
                try { b.data.get(KeyTruce + a.getID(), out ub, 0); } catch { }
                int u = Math.Max(ua, ub);
                if (u <= 0 || u < year) return true;

                BlockedWars++;
                if (BlockedWars <= 10 || (BlockedWars % 50) == 0)
                {
                    ExtLog.Info($"Money: [{a.name}] 与 [{b.name}] 和约未满（至 {u} 年）→ 拒绝宣战（累计 {BlockedWars}）");
                }
                try { Ext1Chronicle.Log(a, "law", $"与{b.name}和约未满，却其宣战。"); } catch { }
                return false;
            }
            catch { return true; }
        }

        // ═══════════ 金库/粮食/战力 工具 ═══════════

        private static bool Alive(Kingdom k)
        {
            if (k == null) return false;
            try
            {
                if (k.data == null) return false;
                return !k.isRekt() && k.isAlive();
            }
            catch { return false; }
        }

        private static List<Kingdom> Kings()
        {
            var list = new List<Kingdom>();
            try
            {
                List<Kingdom> ks = World.world.kingdoms.list;
                if (ks == null) return list;
                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom k = ks[i];
                    if (Alive(k)) list.Add(k);
                }
            }
            catch { }
            return list;
        }

        private static Kingdom FindKingdom(long pId)
        {
            try
            {
                List<Kingdom> ks = World.world.kingdoms.list;
                if (ks == null) return null;
                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom k = ks[i];
                    if (k != null && k.data != null && k.getID() == pId && Alive(k)) return k;
                }
            }
            catch { }
            return null;
        }

        private static List<City> ValidCities(Kingdom k)
        {
            var list = new List<City>();
            if (k == null || k.data == null) return list;
            try
            {
                List<City> cs = k.cities;
                if (cs == null) return list;
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive() || c.kingdom != k) continue; } catch { continue; }
                    list.Add(c);
                }
            }
            catch { }
            return list;
        }

        private static int SafeGold(City c)
        {
            try { return c != null ? c.getResourcesAmount("gold") : 0; } catch { return 0; }
        }

        private static int GoldOf(Kingdom k)
        {
            int s = 0;
            var cs = ValidCities(k);
            for (int i = 0; i < cs.Count; i++) s += SafeGold(cs[i]);
            return s;
        }

        internal static int GoldAvailable(Kingdom k, int pKeepPerCity)
        {
            int s = 0;
            var cs = ValidCities(k);
            for (int i = 0; i < cs.Count; i++)
            {
                int g = SafeGold(cs[i]) - pKeepPerCity;
                if (g > 0) s += g;
            }
            return s;
        }

        private static int PopOf(Kingdom k)
        {
            int s = 0;
            var cs = ValidCities(k);
            for (int i = 0; i < cs.Count; i++)
            {
                try { s += cs[i].getPopulationPeople(); } catch { }
            }
            return s;
        }

        private static int WarriorsOf(Kingdom k)
        {
            int s = 0;
            var cs = ValidCities(k);
            for (int i = 0; i < cs.Count; i++)
            {
                try { s += cs[i].countWarriors(); } catch { }
            }
            return s;
        }

        private static int FoodOf(Kingdom k)
        {
            int s = 0;
            var cs = ValidCities(k);
            for (int i = 0; i < cs.Count; i++)
            {
                try { s += cs[i].countFoodTotal(); } catch { }
            }
            return s;
        }

        private static int FoodNeed(Kingdom k)
        {
            int need = PopOf(k) * 3 - FoodOf(k);
            return need > 0 ? need : 0;
        }

        private static int ProsperityOf(Kingdom k)
        {
            int sum = 0, n = 0;
            var cs = ValidCities(k);
            for (int i = 0; i < cs.Count; i++)
            {
                int v = -1;
                try { cs[i].data.get(KeyEconProsperity, out v, -1); } catch { }
                if (v >= 0) { sum += v; n++; }
            }
            if (n == 0) return 50;
            return sum / n;
        }

        private static bool AtWar(Kingdom k)
        {
            try { if (World.world.wars.hasWars(k)) return true; } catch { }
            // 兜底：直接扫活跃战争（含 hasWars/hashset 漏判的情况）
            try
            {
                var ws = ActiveWarList();
                for (int i = 0; i < ws.Count; i++)
                {
                    War w = ws[i];
                    if (w == null) continue;
                    try { if (w.hasKingdom(k)) return true; } catch { }
                    if (SideHas(w, k)) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool SideHas(War w, Kingdom k)
        {
            try
            {
                var atk = Side(w, true);
                if (atk.Contains(k)) return true;
                var def = Side(w, false);
                return def.Contains(k);
            }
            catch { return false; }
        }

        /// <summary>当前活跃战争：getActiveWars() + 直接扫 wars.list（兜底，防漏）。</summary>
        private static List<War> ActiveWarList()
        {
            var list = new List<War>();
            try
            {
                foreach (War w in World.world.wars.getActiveWars())
                {
                    if (w == null) continue;
                    bool ended = true;
                    try { ended = w.hasEnded(); } catch { }
                    if (ended) continue;
                    if (!list.Contains(w)) list.Add(w);
                }
            }
            catch { }

            try
            {
                List<War> raw = World.world.wars.list;
                if (raw != null)
                {
                    for (int i = 0; i < raw.Count; i++)
                    {
                        War w = raw[i];
                        if (w == null) continue;
                        bool ended = true;
                        try { ended = w.hasEnded(); } catch { }
                        if (ended) continue;
                        if (!list.Contains(w)) list.Add(w);
                    }
                }
            }
            catch { }
            return list;
        }

        /// <summary>年度战争诊断：每年有战争时打一行（查「宣战后没军费/没求和」这类漏判）。</summary>
        private static void DiagWars()
        {
            var ws = ActiveWarList();
            if (ws.Count == 0) return;

            for (int i = 0; i < ws.Count; i++)
            {
                War w = ws[i];
                if (w == null) continue;
                string ma = "?", md = "?";
                try { Kingdom x = w.getMainAttacker(); if (x != null && Alive(x)) ma = x.name; } catch { }
                try { Kingdom x = w.getMainDefender(); if (x != null && Alive(x)) md = x.name; } catch { }
                var atk = Side(w, true);
                var def = Side(w, false);
                int age = 0; try { age = w.getAge(); } catch { }
                bool total = false; try { total = w.isTotalWar(); } catch { }

                if (total)
                {
                    ExtLog.Info($"WarDiag: 战争#{w.getID()} 总战=True（无主守：1 国 vs 全世界） 主攻[{ma}] 攻[{JoinNames(atk)}] 守[{JoinNames(def)}] 年={age}");
                }
                else
                {
                    ExtLog.Info($"WarDiag: 战争#{w.getID()} 总战=False 主攻[{ma}] 主守[{md}] 攻[{JoinNames(atk)}] 守[{JoinNames(def)}] 年={age}");
                }
            }
        }

        private static string JoinNames(List<Kingdom> pList)
        {
            if (pList == null || pList.Count == 0) return "-";
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < pList.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append(pList[i] != null ? pList[i].name : "?");
            }
            return sb.ToString();
        }

        private static float PowerOf(Kingdom k)
        {
            return WarriorsOf(k) * 2f + PopOf(k) * 0.2f + GoldOf(k) / 100f;
        }

        private static float SidePower(List<Kingdom> pSide)
        {
            float s = 0f;
            for (int i = 0; i < pSide.Count; i++) s += PowerOf(pSide[i]);
            return s;
        }

        private static Kingdom Strongest(List<Kingdom> pList)
        {
            Kingdom best = null;
            float bestPow = -1f;
            for (int i = 0; i < pList.Count; i++)
            {
                Kingdom k = pList[i];
                if (!Alive(k)) continue;
                float p = PowerOf(k);
                if (p > bestPow) { bestPow = p; best = k; }
            }
            return best;
        }

        /// <summary>战争某一方的存活成员（用 getAttackers/getDefenders：进行中=当前成员，已结束=历史成员；
        /// 列表为空时兜底用 getAllAttackers/getAllDefenders）。</summary>
        private static List<Kingdom> Side(War w, bool pAttackers)
        {
            var list = RawSide(w, pAttackers, false);
            if (list.Count == 0) list = RawSide(w, pAttackers, true);
            return list;
        }

        private static List<Kingdom> RawSide(War w, bool pAttackers, bool pAll)
        {
            var list = new List<Kingdom>();
            try
            {
                IEnumerable<Kingdom> src;
                if (pAll) src = pAttackers ? w.getAllAttackers() : w.getAllDefenders();
                else src = pAttackers ? w.getAttackers() : w.getDefenders();
                if (src != null)
                {
                    foreach (Kingdom k in src)
                    {
                        if (k == null || !Alive(k)) continue;
                        if (!list.Contains(k)) list.Add(k);
                    }
                }
            }
            catch { }
            return list;
        }

        // ═══════════ 和约读写 ═══════════

        private static void WriteTruce(Kingdom a, Kingdom b, int pUntil)
        {
            if (a == null || b == null || ReferenceEquals(a, b) || a.data == null || b.data == null) return;
            try { a.data.set(KeyTruce + b.getID(), pUntil); } catch { }
            try { b.data.set(KeyTruce + a.getID(), pUntil); } catch { }
        }

        // ═══════════ 转账 ═══════════

        /// <summary>从 pFrom 各城抽金（每城留 pKeepPerCity）→ pTo（首都优先，逐城试）。返回实际搬到的数量。</summary>
        private static int TransferGold(Kingdom pFrom, Kingdom pTo, int pAmount, int pKeepPerCity, out int pShortfall)
        {
            pShortfall = 0;
            if (pFrom == null || pTo == null || ReferenceEquals(pFrom, pTo) || pAmount <= 0)
            {
                if (pAmount > 0) pShortfall = pAmount;
                return 0;
            }

            int moved = 0;
            try
            {
                var srcs = ValidCities(pFrom);
                var dsts = ValidCities(pTo);
                if (srcs.Count == 0 || dsts.Count == 0) { pShortfall = pAmount; return 0; }

                var dstOrder = new List<City>();
                try
                {
                    City cap = pTo.capital;
                    if (cap != null && cap.data != null && dsts.Contains(cap)) dstOrder.Add(cap);
                }
                catch { }
                for (int i = 0; i < dsts.Count; i++)
                    if (!dstOrder.Contains(dsts[i])) dstOrder.Add(dsts[i]);

                srcs.Sort(delegate (City a, City b) { return SafeGold(b).CompareTo(SafeGold(a)); });

                int remaining = pAmount;
                for (int i = 0; i < srcs.Count && remaining > 0; i++)
                {
                    City s = srcs[i];
                    int avail = SafeGold(s) - pKeepPerCity;
                    if (avail <= 0) continue;
                    int take = Math.Min(avail, remaining);
                    for (int j = 0; j < dstOrder.Count && take > 0; j++)
                    {
                        int got = CommercialStateSystem.MoveResource(s, dstOrder[j], "gold", take);
                        if (got > 0)
                        {
                            moved += got;
                            remaining -= got;
                            take -= got;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Money.TransferGold: " + e.Message);
            }

            if (moved < pAmount) pShortfall = pAmount - moved;
            return moved;
        }

        /// <summary>纯抽金（不搬给别国，军费用）：可从城市金库抽到 pKeepPerCity（军费传 0）。</summary>
        internal static int TakeGold(Kingdom k, int pAmount, int pKeepPerCity)
        {
            int taken = 0;
            if (k == null || pAmount <= 0) return 0;
            try
            {
                var srcs = ValidCities(k);
                srcs.Sort(delegate (City a, City b) { return SafeGold(b).CompareTo(SafeGold(a)); });

                int remaining = pAmount;
                for (int i = 0; i < srcs.Count && remaining > 0; i++)
                {
                    City c = srcs[i];
                    int avail = SafeGold(c) - pKeepPerCity;
                    if (avail <= 0) continue;
                    int take = Math.Min(avail, remaining);
                    int before = SafeGold(c);
                    try { c.takeResource("gold", take); } catch { }
                    int removed = before - SafeGold(c);
                    if (removed > 0)
                    {
                        taken += removed;
                        remaining -= removed;
                    }
                }
            }
            catch { }
            return taken;
        }

        /// <summary>从 pFrom 各城粮库搬粮 → pTo（不抽穿：调用方已用比例限制总量）。返回实际搬到的数量。</summary>
        private static int TransferFood(Kingdom pFrom, Kingdom pTo, int pAmount)
        {
            if (pFrom == null || pTo == null || ReferenceEquals(pFrom, pTo) || pAmount <= 0) return 0;

            int moved = 0;
            try
            {
                var srcs = ValidCities(pFrom);
                var dsts = ValidCities(pTo);
                if (srcs.Count == 0 || dsts.Count == 0) return 0;

                var dstOrder = new List<City>();
                try
                {
                    City cap = pTo.capital;
                    if (cap != null && cap.data != null && dsts.Contains(cap)) dstOrder.Add(cap);
                }
                catch { }
                for (int i = 0; i < dsts.Count; i++)
                    if (!dstOrder.Contains(dsts[i])) dstOrder.Add(dsts[i]);

                // 粮多的城先出
                srcs.Sort(delegate (City a, City b)
                {
                    int fa = 0, fb = 0;
                    try { fa = a.countFoodTotal(); } catch { }
                    try { fb = b.countFoodTotal(); } catch { }
                    return fb.CompareTo(fa);
                });

                ResType[] types = new ResType[]
                {
                    ResType.Ingredient, ResType.Ingredient_Food, ResType.Food
                };

                int remaining = pAmount;
                for (int i = 0; i < srcs.Count && remaining > 0; i++)
                {
                    City s = srcs[i];
                    var slots = s.getTotalResourceSlots(types);
                    if (slots == null) continue;

                    List<string> ids = new List<string>();
                    List<int> amts = new List<int>();
                    foreach (CityStorageSlot sl in slots)
                    {
                        if (sl == null) continue;
                        if (string.IsNullOrEmpty(sl.id) || sl.amount <= 0) continue;
                        if (ids.Contains(sl.id)) continue;
                        ids.Add(sl.id);
                        amts.Add(sl.amount);
                    }

                    for (int r = 0; r < ids.Count && remaining > 0; r++)
                    {
                        int take = Math.Min(amts[r], remaining);
                        if (take <= 0) continue;
                        for (int j = 0; j < dstOrder.Count && take > 0; j++)
                        {
                            int got = CommercialStateSystem.MoveResource(s, dstOrder[j], ids[r], take);
                            if (got > 0)
                            {
                                moved += got;
                                remaining -= got;
                                take -= got;
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Money.TransferFood: " + e.Message);
            }
            return moved;
        }

        // ═══════════ 文言数字（≤999） ═══════════

        private static string CnNum(int n)
        {
            if (n <= 0) return "零";
            if (n > 999) n = 999;
            string[] d = { "零", "一", "二", "三", "四", "五", "六", "七", "八", "九" };
            int bai = n / 100;
            int rest = n % 100;
            int shi = rest / 10;
            int ge = rest % 10;

            var sb = new System.Text.StringBuilder();
            if (bai > 0)
            {
                sb.Append(d[bai]).Append("百");
                if (rest > 0 && rest < 10) sb.Append("零");
            }
            if (shi > 0)
            {
                if (bai == 0 && shi == 1) sb.Append("十");
                else sb.Append(d[shi]).Append("十");
            }
            if (ge > 0) sb.Append(d[ge]);
            return sb.ToString();
        }
    }
}
