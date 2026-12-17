using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.Chronicle;
using ZongFaZhiExt.Economy;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 和谈与战果（2026-12-18；P0-1/2/3，借鉴 外交大修 Diplomacy Overhaul 的 PeaceTalks）：
    ///
    ///   · 战争分数（Score）= 80×(敌方失城比 − 我方失城比) + 20×首都(失/未失) + 10×实力差
    ///       失城比 = (开战城数 − 现城数)/开战城数；开战/参战时在 war.data 快照城数与首都
    ///   · 战意期望（Expectation）= max(0, 40 − 4×战龄 − 40×伤亡比)
    ///       → 只有 |score| ≥ 胜方期望，才谈得成（久战/伤亡大 → 期望下降 → 更容易停）
    ///   · 四档条约（gap = |score|）：<20 白和；≥20 赔款；≥50 赔款+割城；≥80 赔款+称臣
    ///   · 赔款：一次性 = 败者国库 20% + 每城库存金 20%（割城/称臣档 30%）→ 胜者（无分期 → 无违约）
    ///   · 割城：割 1 座非首都城给胜者（优先邻接胜者的，否则离胜者首都最近的）
    ///   · 称臣：败国成为胜国「称臣国」：15 年内不得对宗主宣战、每年岁贡（可动用 5%）；到期/宗主亡自动解除
    ///   · 写完 war.data（条约档/赔款/割城/称臣）→ 战争窗口显示：战果、可谈和约；战后显示条款/赔款/割城
    ///   · 仍走原版 endWar；若 endWar 之后 hasEnded() 仍 false → 兜底收场（防「和约写了、仗还在」）
    ///
    /// 日志：`Peace: [A] 请成于 [B]：赔款 N、割 X 城、称臣（战 N 年，战果分 ±M）`
    /// 统计：MoneyDiag 末尾 `和约 N（白和 a/赔款 b/割城 c/称臣 d），割城 k 座，岁贡 g gold`
    /// </summary>
    internal static class PeaceTalksSystem
    {
        public static bool Enabled = true;

        // ── 战果分（借 DO 的权重）──
        public const float CityWeight = 80f;
        public const float CapitalWeight = 20f;
        public const float PowerWeight = 10f;
        // ── 战意期望 ──
        public const float ExpectBase = 40f;
        public const float ExpectYear = 4f;
        public const float ExpectLoss = 40f;
        // ── 条约档位（gap）──
        public const int TierReparations = 20;
        public const int TierCession = 50;
        public const int TierSubmission = 80;
        // ── 赔款 ──
        public const int RepRate = 20;            // 赔款档 20%
        public const int CessionExtraRate = 10;   // 割城/称臣档 +10% = 30%
        // ── 称臣 ──
        public const int SubjectYears = 15;        // 称臣/和约期限（年）
        public const int TributeRate = 5;          // 岁贡 = 可动用金 × 5%
        // ── 最短开战年数（与旧 PEACE_MIN_YEARS=3 一致）──
        public const int MinYears = 3;

        public const int TreatyWhite = 1, TreatyReparations = 2, TreatyCession = 3, TreatySubmissionV = 4;

        // war.data / kingdom.data 键
        public const string KeyCities = "ext1_ws_cities_";     // + kingdomId
        public const string KeyCapital = "ext1_ws_capital_";   // + kingdomId
        public const string KeyTreatyTier = "ext1_treaty_tier";
        public const string KeyWinSide = "ext1_treaty_win";
        public const string KeyGap = "ext1_treaty_gap";
        public const string KeyTreatyPaid = "ext1_treaty_paid";
        public const string KeyTierName = "ext1_treaty_name";
        public const string KeyCededCity = "ext1_treaty_city";
        public const string KeySubjectName = "ext1_treaty_subject";
        public const string KeySubjectTo = "ext1_subject_to";
        public const string KeySubjectSince = "ext1_subject_since";
        public const string KeySubjectUntil = "ext1_subject_until";

        public static int Treaties, T_White, T_Reparations, T_Cession, T_Submission, T_CededCities, T_TributePaid;

        public static void Reset()
        {
            Treaties = T_White = T_Reparations = T_Cession = T_Submission = T_CededCities = T_TributePaid = 0;
        }

        public static string Stat()
        {
            return $"和约 {Treaties}（白和 {T_White}/赔款 {T_Reparations}/割城 {T_Cession}/称臣 {T_Submission}），割城 {T_CededCities} 座，岁贡 {T_TributePaid} gold";
        }

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (!Enabled || pHarmony == null) return;
            try
            {
                MethodInfo m1 = AccessTools.Method(typeof(War), "joinAttackers", new[] { typeof(Kingdom) });
                if (m1 != null)
                {
                    pHarmony.Patch(m1, postfix: new HarmonyMethod(typeof(PeaceTalksSystem), nameof(OnJoinAttackers)));
                    ExtLog.Info("Peace: 已挂 War.joinAttackers（战果快照：开战城数/首都）");
                }
                else ExtLog.Warn("Peace: 未找到 War.joinAttackers");

                MethodInfo m2 = AccessTools.Method(typeof(War), "joinDefenders", new[] { typeof(Kingdom) });
                if (m2 != null)
                {
                    pHarmony.Patch(m2, postfix: new HarmonyMethod(typeof(PeaceTalksSystem), nameof(OnJoinDefenders)));
                    ExtLog.Info("Peace: 已挂 War.joinDefenders（战果快照）");
                }
                else ExtLog.Warn("Peace: 未找到 War.joinDefenders");
            }
            catch (Exception e) { ExtLog.Warn("Peace: join 挂载失败 " + e.Message); }

            try
            {
                Type tWin = ZongFaZhiExt.Cities.CityTierSystem.FindGameType("WarWindow");
                if (tWin == null) tWin = FindTypeByName("WarWindow");
                if (tWin != null)
                {
                    MethodInfo m = tWin.GetMethod("showStatsRows", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (m != null)
                    {
                        pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(PeaceTalksSystem), nameof(WarRowsPostfix)));
                        ExtLog.Info("Peace: 已挂 WarWindow.showStatsRows（追加：战果/可谈和约/和约条款）");
                    }
                    else ExtLog.Warn("Peace: 未找到 WarWindow.showStatsRows");
                }
                else ExtLog.Warn("Peace: 未找到 WarWindow");
            }
            catch (Exception e) { ExtLog.Warn("Peace: WarWindow 挂载失败 " + e.Message); }
        }

        private static void OnJoinAttackers(War __instance, Kingdom pKingdom)
        {
            try { if (Enabled && __instance != null && pKingdom != null) RecordJoin(__instance, pKingdom); } catch { }
        }

        private static void OnJoinDefenders(War __instance, Kingdom pKingdom)
        {
            try { if (Enabled && __instance != null && pKingdom != null) RecordJoin(__instance, pKingdom); } catch { }
        }

        private static Type FindTypeByName(string pName)
        {
            try
            {
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type t = null;
                    try { t = a.GetType(pName, false); } catch { }
                    if (t != null) return t;
                }
            }
            catch { }
            return null;
        }

        // ═══════════ 战果快照 ═══════════

        public static void RecordJoin(War w, Kingdom k)
        {
            if (w == null || w.data == null || k == null || k.data == null) return;
            try
            {
                long id = k.getID();
                int have = -1;
                try { w.data.get(KeyCities + id, out have, -1); } catch { have = -1; }
                if (have >= 0) return;
                int n = 0; try { n = k.countCities(); } catch { n = 0; }
                w.data.set(KeyCities + id, n);
                long cap = -1L;
                try { if (k.capital != null) cap = k.capital.getID(); } catch { cap = -1L; }
                w.data.set(KeyCapital + id, cap);
            }
            catch { }
        }

        private static float Lost(War w, Kingdom k)
        {
            if (w == null || k == null) return 0f;
            RecordJoin(w, k);
            int start = 0;
            try { w.data.get(KeyCities + k.getID(), out start, 0); } catch { start = 0; }
            if (start <= 0) return 0f;
            int now = 0; try { now = k.countCities(); } catch { now = 0; }
            return Mathf.Clamp01((float)(start - now) / start);
        }

        private static bool CapitalTaken(War w, Kingdom k)
        {
            if (w == null || k == null) return false;
            long id = -1L;
            try { w.data.get(KeyCapital + k.getID(), out id, -1L); } catch { id = -1L; }
            if (id < 0) return false;
            City c = null;
            try { c = World.world.cities.get(id); } catch { c = null; }
            if (c == null || c.kingdom == null) return false;
            try
            {
                if (!c.isAlive()) return false;
                return w.isAttacker(k) ? w.isDefender(c.kingdom) : w.isAttacker(c.kingdom);
            }
            catch { return false; }
        }

        /// <summary>战果分（对 pKingdom 视角，正=占优）。</summary>
        public static float Score(War w, Kingdom k)
        {
            if (w == null || k == null || k.data == null) return 0f;
            Kingdom other = null;
            try { other = w.isAttacker(k) ? w.getMainDefender() : w.getMainAttacker(); } catch { other = null; }
            if (other == null || ReferenceEquals(other, k)) return 0f;

            float sc = (Lost(w, other) - Lost(w, k)) * CityWeight;
            if (CapitalTaken(w, other)) sc += CapitalWeight;
            if (CapitalTaken(w, k)) sc -= CapitalWeight;
            float mine = 0f, theirs = 0f;
            try { mine = MoneyDiplomacySystem.PowerOf(k); theirs = MoneyDiplomacySystem.PowerOf(other); } catch { }
            if (mine + theirs > 0.001f) sc += (mine - theirs) / (mine + theirs) * PowerWeight;
            return Mathf.Clamp(sc, -100f, 100f);
        }

        /// <summary>胜方战意期望：越打越久、伤亡越大 → 越愿意收手。</summary>
        public static float Expectation(War w, Kingdom k)
        {
            int age = 0; try { age = w.getAge(); } catch { age = 0; }
            bool att = true; try { att = w.isAttacker(k); } catch { att = true; }
            int dead = 0, alive = 0;
            try { dead = att ? w.getDeadAttackers() : w.getDeadDefenders(); alive = att ? w.countAttackersWarriors() : w.countDefendersWarriors(); } catch { }
            float losses = (dead + alive) > 0 ? dead / (float)(dead + alive) : 0f;
            return Mathf.Max(0f, ExpectBase - age * ExpectYear - losses * ExpectLoss);
        }

        public static int TierOf(int pGap)
        {
            if (pGap >= TierSubmission) return TreatySubmissionV;
            if (pGap >= TierCession) return TreatyCession;
            if (pGap >= TierReparations) return TreatyReparations;
            return TreatyWhite;
        }

        public static string TierName(int pTier)
        {
            switch (pTier)
            {
                case TreatyReparations: return "赔款";
                case TreatyCession: return "赔款+割城";
                case TreatySubmissionV: return "赔款+称臣";
                case TreatyWhite: return "白和";
            }
            return "—";
        }

        private static bool AlreadyTreaty(War w)
        {
            try
            {
                int t = 0;
                w.data.get(KeyTreatyTier, out t, 0);
                return t > 0;
            }
            catch { return false; }
        }

        // ═══════════ 年度：和谈判定 + 称臣岁贡 ═══════════

        public static void Tick(int pYear)
        {
            if (!Enabled || !SafetyGuard.On("和平")) return;
            try
            {
                if (World.world == null || World.world.kingdoms == null) return;

                TickSubjects(pYear);

                List<War> wars = MoneyDiplomacySystem.ActiveWarList();
                for (int i = 0; i < wars.Count; i++)
                {
                    War w = wars[i];
                    try
                    {
                        if (w == null || w.hasEnded() || w.isTotalWar()) continue;
                        if (AlreadyTreaty(w)) continue;

                        int age = 0; try { age = w.getAge(); } catch { age = 0; }
                        if (age < MinYears) continue;

                        Kingdom ma = null, md = null;
                        try { ma = w.getMainAttacker(); md = w.getMainDefender(); } catch { }
                        if (ma == null || md == null || ReferenceEquals(ma, md)) continue;
                        if (!MoneyDiplomacySystem.Alive(ma) || !MoneyDiplomacySystem.Alive(md)) continue;

                        float score = Score(w, ma);
                        Kingdom winner = score >= 0f ? ma : md;
                        Kingdom loser = score >= 0f ? md : ma;

                        float gap = Mathf.Abs(score);
                        float exp = Expectation(w, winner);
                        if (gap < exp) continue;            // 胜方还没打够 / 没打疼 → 继续打

                        Settle(w, pYear, winner, loser, Mathf.RoundToInt(gap));
                    }
                    catch (Exception e) { SafetyGuard.Fail("和平", e); ExtLog.Debug("PeaceTalks.war: " + e.Message); }
                }
            }
            catch (Exception e)
            {
                SafetyGuard.Fail("和平", e);
                ExtLog.Debug("PeaceTalks.Tick: " + e.Message);
            }
        }

        // ═══════════ 缔约 ═══════════

        private static void Settle(War w, int pYear, Kingdom winner, Kingdom loser, int pGap)
        {
            if (w == null || winner == null || loser == null || ReferenceEquals(winner, loser)) return;

            bool attackersWin = false;
            try { attackersWin = w.isAttacker(winner); } catch { attackersWin = false; }

            int tier = TierOf(pGap);
            int loserCities = 0; try { loserCities = loser.countCities(); } catch { loserCities = 0; }
            // 2026-12-18 验收修：败者已无城 → 无可赔/可割/可称臣 → 白和（此前会被降级成「赔款（无赔款）」）
            if (loserCities <= 0) tier = TreatyWhite;

            // 先写 tier（OnLostWar 看到已有条约 → 不重复赔款）
            try { w.data.set(KeyTreatyTier, tier); } catch { }
            try { w.data.set(KeyWinSide, attackersWin ? 1 : 0); } catch { }
            try { w.data.set(KeyGap, pGap); } catch { }

            int paid = 0;
            if (tier != TreatyWhite)
            {
                int rate = RepRate + (tier >= TreatyCession ? CessionExtraRate : 0);
                paid = ReparationsOnce(loser, winner, rate);
                if (paid > 0) { MoneyDiplomacySystem.ReparationsCount++; MoneyDiplomacySystem.ReparationsPaid += paid; }
            }

            // 2026-12-18 验收修：赔款档若一分钱也拿不出（本局各国国库 0 / 城金见底）：
            //   先试「以地抵赔」（改判割城）；连可割的非首都城都没有 → 白和。不再出现「赔款（无赔款）」。
            bool cessionFallback = false;
            if (tier == TreatyReparations && paid <= 0)
            {
                City pick = null;
                try { pick = PickCessionCity(loser, winner); } catch { pick = null; }
                if (pick != null) { tier = TreatyCession; cessionFallback = true; }
                else tier = TreatyWhite;
                try { w.data.set(KeyTreatyTier, tier); } catch { }
            }
            try { w.data.set(KeyTreatyPaid, paid); } catch { }

            int until = pYear + (tier == TreatySubmissionV ? SubjectYears : MoneyDiplomacySystem.TRUCE_YEARS);
            WriteTruceAll(w, until);

            if (tier == TreatyWhite)
            {
                EndWarSafe(w, WarWinner.Peace);
            }
            else
            {
                EndWarSafe(w, attackersWin ? WarWinner.Attackers : WarWinner.Defenders);
            }

            // 割城：endWar 之后，割 1 座非首都城（普通城优先，其次据点/殖民地；邻接胜者优先，否则近胜者首都）
            City ceded = null;
            if (tier >= TreatyCession)
            {
                try { ceded = CedeOneCity(loser, winner); } catch (Exception e) { SafetyGuard.Fail("和平", e); }
                if (ceded != null)
                {
                    T_CededCities++;
                    try { w.data.set(KeyCededCity, ceded.name ?? ""); } catch { }
                }
            }

            // 称臣
            bool submitted = false;
            if (tier == TreatySubmissionV)
            {
                submitted = MakeSubject(loser, winner, pYear);
                if (submitted) { try { w.data.set(KeySubjectName, loser.name ?? ""); } catch { } }
            }

            // 统计
            Treaties++;
            if (tier == TreatyWhite) T_White++;
            else if (tier == TreatyReparations) T_Reparations++;
            else if (tier == TreatyCession) T_Cession++;
            else T_Submission++;

            // 实际档名（按实付/实割/实称写，免「赔款（无赔款）」）
            string tName;
            if (tier == TreatyWhite) tName = "白和";
            else if (tier == TreatyReparations) tName = "赔款";
            else if (tier == TreatyCession) tName = paid > 0 ? "赔款+割城" : (ceded != null ? "割城（以地抵赔）" : "赔款+割城");
            else tName = paid > 0 ? "赔款+称臣" : "称臣";
            if (cessionFallback) tName = "割城（以地抵赔）";
            try { w.data.set(KeyTierName, tName); } catch { }

            // 日志 + 史
            string wn = winner.name ?? "?", ln = loser.name ?? "?";
            string extras = "";
            if (paid > 0) extras += $"赔款 {paid} gold";
            if (ceded != null) extras += (extras.Length > 0 ? "、" : "") + $"割让{ceded.name}";
            if (submitted) extras += (extras.Length > 0 ? "、" : "") + "称臣（岁贡）";
            if (extras.Length == 0)
            {
                if (tier == TreatyWhite && pGap >= 20) extras = "败者已无城可赔/可割 → 白和";
                else extras = "无赔款";
            }

            ExtLog.Info($"Peace: [{ln}] 请成于 [{wn}]：{tName}（{extras}；战 {SafeAge(w)} 年，战果分 ±{pGap}；和约至 {until} 年）");
            try
            {
                string classical;
                if (tier == TreatyWhite) classical = pGap >= 20 ? $"{ln}与{wn}罢兵；{ln}已无城，无可输。" : $"{ln}与{wn}罢兵，各守旧疆。";
                else if (tier == TreatyCession && ceded != null) classical = paid > 0 ? $"{ln}请成于{wn}，输金{Cn(paid)}、割让{ceded.name}，和约{MoneyDiplomacySystem.TRUCE_YEARS}年。" : $"{ln}请成于{wn}，无金可输，割让{ceded.name}以抵，和约{MoneyDiplomacySystem.TRUCE_YEARS}年。";
                else if (submitted) classical = $"{ln}请成于{wn}，输金{Cn(paid)}，称臣纳贡，岁输金币，约{SubjectYears}年。";
                else classical = $"{ln}请成于{wn}，输金{Cn(paid)}，和约{MoneyDiplomacySystem.TRUCE_YEARS}年。";
                Ext1Chronicle.Log(loser, "war", classical);
                Ext1Chronicle.RecordDiplomacy(loser, tier == TreatyWhite ? "PeaceTreaty" : "Reparations", $"{ln}" + (tier == TreatyWhite ? "与" : "请成于") + $"{wn}" + (paid > 0 ? $"，赔金{Cn(paid)}" : "") + (ceded != null ? $"，割让{ceded.name}" : "") + (submitted ? "，称臣纳贡" : "") + "。", winner, ceded);
            }
            catch (Exception e) { ExtLog.Debug("Peace.chronicle: " + e.Message); }
        }

        private static int SafeAge(War w)
        {
            try { return w.getAge(); } catch { return 0; }
        }

        private static void WriteTruceAll(War w, int pUntil)
        {
            try
            {
                List<Kingdom> atk = MoneyDiplomacySystem.Side(w, true);
                List<Kingdom> def = MoneyDiplomacySystem.Side(w, false);
                for (int i = 0; i < atk.Count; i++)
                    for (int j = 0; j < def.Count; j++)
                        MoneyDiplomacySystem.WriteTruce(atk[i], def[j], pUntil);
            }
            catch { }
        }

        private static void EndWarSafe(War w, WarWinner pResult)
        {
            try { World.world.wars.endWar(w, pResult); }
            catch (Exception e) { SafetyGuard.Fail("和平", e); ExtLog.Warn("Peace.endWar 异常: " + e.GetType().Name + " " + e.Message); }

            try
            {
                bool ended = false;
                try { ended = w.hasEnded(); } catch { }
                if (ended) return;
                long id = 0; try { id = w.getID(); } catch { }
                ExtLog.Warn($"Peace: 和谈后战争#{id} 未结束（endWar 未生效）→ 兜底收场");
                try { w.setWinner(pResult); } catch { }
                try { w.endForSides(pResult); } catch (Exception e2) { ExtLog.Warn("Peace.endForSides 兜底: " + e2.Message); }
                try { if (!w.hasEnded()) w.data.died_time = World.world.getCurWorldTime(); } catch (Exception e3) { ExtLog.Warn("Peace.set_died_time 兜底: " + e3.Message); }
                try { World.world.wars.warStateChanged(); } catch { }
            }
            catch (Exception e) { ExtLog.Debug("Peace.EndWarSafe: " + e.Message); }
        }

        // ═══════════ 赔款（一次性按 %） ═══════════

        /// <summary>一次性赔款：败者国库 rate% + 每城库存金 rate% → 胜者（国库/城市）。返回实付。</summary>
        public static int ReparationsOnce(Kingdom loser, Kingdom winner, int pRate)
        {
            if (loser == null || winner == null || ReferenceEquals(loser, winner) || pRate <= 0) return 0;
            int paid = 0;
            try
            {
                int tr = 0;
                try { tr = EconomySystem.GetTreasury(loser); } catch { tr = 0; }
                int t = tr * pRate / 100;
                if (t > 0)
                {
                    int took = 0;
                    try { took = EconomySystem.TakeTreasury(loser, t); } catch { took = 0; }
                    if (took > 0)
                    {
                        paid += took;
                        try { EconomySystem.AddTreasury(winner, took); } catch { }
                        // 2026-12-18 二期：国库赔款也按距离损耗（从接收方扣回并销毁）
                        try
                        {
                            int tl = EconomySystem.GoldTransferLoss(loser, winner, took);
                            if (tl > 0)
                            {
                                int back = 0;
                                try { back += EconomySystem.TakeTreasury(winner, tl); } catch { }
                                if (back < tl) { try { back += MoneyDiplomacySystem.TakeGold(winner, tl - back, 0); } catch { } }
                                paid -= back;
                                MoneyDiplomacySystem.TransferLossGold += back;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            try
            {
                int want = 0;
                List<City> cs = MoneyDiplomacySystem.ValidCities(loser);
                for (int i = 0; i < cs.Count; i++)
                {
                    int g = MoneyDiplomacySystem.SafeGold(cs[i]);
                    int take = g * pRate / 100;
                    if (take > 0) want += take;
                }
                if (want > 0)
                {
                    int sf;
                    int moved = MoneyDiplomacySystem.TransferGold(loser, winner, want, MoneyDiplomacySystem.GOLD_KEEP, out sf);
                    if (moved > 0) paid += moved;
                }
            }
            catch { }
            return paid;
        }

        // ═══════════ 割城 ═══════════

        private static City PickCessionCity(Kingdom loser, Kingdom winner)
        {
            if (loser == null || winner == null || ReferenceEquals(loser, winner)) return null;
            List<City> cs = MoneyDiplomacySystem.ValidCities(loser);
            if (cs.Count <= 1) return null;
            City winCap = null; try { winCap = winner.capital; } catch { }

            City best = null;
            int bestRank = int.MinValue;
            float bestDist = float.MaxValue;
            for (int i = 0; i < cs.Count; i++)
            {
                City c = cs[i];
                if (c == null) continue;
                bool isCap = false; try { isCap = (c == loser.capital); } catch { }
                if (isCap) continue;
                bool special = false;
                try
                {
                    StateKind k = StateKindSystem.GetCityKind(c);
                    special = (k == StateKind.Stronghold || k == StateKind.Colony || k == StateKind.Commercial);
                }
                catch { special = false; }
                int adj = 0;
                try
                {
                    c.recalculateNeighbourCities();
                    var nb = c.neighbours_cities;
                    if (nb != null) foreach (City n in nb) if (n != null && n.kingdom == winner) adj++;
                }
                catch { adj = 0; }
                float dist = float.MaxValue;
                if (winCap != null) { try { dist = Vector2.Distance(c.city_center, winCap.city_center); } catch { dist = float.MaxValue; } }
                int rank = (special ? 0 : 10000) + adj * 100;   // 2026-12-18 验收修：普通城优先，其次邻接胜者城数
                if (rank > bestRank || (rank == bestRank && dist < bestDist))
                { bestRank = rank; bestDist = dist; best = c; }
            }
            return best;
        }

        private static City CedeOneCity(Kingdom loser, Kingdom winner)
        {
            City best = PickCessionCity(loser, winner);
            if (best == null) return null;
            try
            {
                // 2026-12-18：割城不是「战利品捕获」→ 抑制 ColonySystem 的捕获队列（否则割给商业国会被转成殖民地）
                try { ColonySystem.SuppressNextCapture = true; } catch { }
                best.joinAnotherKingdom(winner, false, false);
                try { ColonySystem.SuppressNextCapture = false; } catch { }
                if (best.kingdom == winner) return best;
            }
            catch (Exception e) { SafetyGuard.Fail("和平", e); ExtLog.Warn("Peace.cede 异常: " + e.Message); }
            try { ColonySystem.SuppressNextCapture = false; } catch { }
            return null;
        }

        // ═══════════ 称臣（轻量：岁贡 + 不得犯宗主） ═══════════

        private static bool MakeSubject(Kingdom loser, Kingdom winner, int pYear)
        {
            if (loser == null || winner == null || ReferenceEquals(loser, winner)) return false;
            try
            {
                loser.data.set(KeySubjectTo, winner.getID());
                loser.data.set(KeySubjectSince, pYear);
                loser.data.set(KeySubjectUntil, pYear + SubjectYears);
                WriteTruceAll2(loser, winner, pYear + SubjectYears);
                ExtLog.Info($"Peace: [{loser.name}] 称臣于 [{winner.name}]（{SubjectYears} 年；年贡=可动用金×{TributeRate}%；期间不得对宗主宣战）");
                return true;
            }
            catch (Exception e) { SafetyGuard.Fail("和平", e); return false; }
        }

        private static void WriteTruceAll2(Kingdom a, Kingdom b, int pUntil)
        {
            try { MoneyDiplomacySystem.WriteTruce(a, b, pUntil); } catch { }
        }

        private static void TickSubjects(int pYear)
        {
            try
            {
                List<Kingdom> ks = MoneyDiplomacySystem.Kings();
                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom k = ks[i];
                    if (k == null || k.data == null) continue;
                    long to = -1L;
                    try { k.data.get(KeySubjectTo, out to, -1L); } catch { to = -1L; }
                    if (to < 0L) continue;

                    Kingdom lord = MoneyDiplomacySystem.FindKingdom(to);
                    int until = 0;
                    try { k.data.get(KeySubjectUntil, out until, 0); } catch { until = 0; }

                    if (lord == null || ReferenceEquals(lord, k) || !MoneyDiplomacySystem.Alive(lord) || pYear > until)
                    {
                        ClearSubject(k);
                        ExtLog.Info($"Peace: [{k.name}] 称臣之约终（{(lord == null ? "宗主已亡" : "期满")}）→ 复为独立");
                        continue;
                    }

                    int avail = MoneyDiplomacySystem.PayableOf(k);
                    if (avail < 3) continue;
                    int want = Math.Max(1, avail * TributeRate / 100);
                    if (want > avail) want = avail;
                    int paid = 0;
                    try { paid = MoneyDiplomacySystem.PayGold(k, lord, want); } catch { paid = 0; }
                    if (paid > 0)
                    {
                        T_TributePaid += paid;
                        ExtLog.Info($"Peace: [{k.name}] 称臣岁贡 {paid} gold → [{lord.name}]（可动用 {avail}）");
                    }
                }
            }
            catch (Exception e) { SafetyGuard.Fail("和平", e); ExtLog.Debug("PeaceTalks.TickSubjects: " + e.Message); }
        }

        private static void ClearSubject(Kingdom k)
        {
            try { k.data.set(KeySubjectTo, -1L); } catch { }
            try { k.data.set(KeySubjectUntil, 0); } catch { }
            try { k.data.set(KeySubjectSince, 0); } catch { }
        }

        // ═══════════ 战争窗口：战果 / 可谈和约 / 条款 ═══════════

        private static Type _tMetaType;
        private static object _metaNone;
        private static MethodInfo _miShowStatRow;
        private static FieldInfo _fiSelectedWar;
        private static bool _uiReflected;

        private static void EnsureUI()
        {
            if (_uiReflected) return;
            try
            {
                Type tStats = ZongFaZhiExt.Cities.CityTierSystem.FindGameType("StatsWindow") ?? FindTypeByName("StatsWindow");
                if (tStats != null)
                {
                    MethodInfo best = null;
                    foreach (MethodInfo m in tStats.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        if (m.Name != "showStatRow") continue;
                        if (best == null || m.GetParameters().Length > best.GetParameters().Length) best = m;
                    }
                    _miShowStatRow = best;
                }
                _tMetaType = ZongFaZhiExt.Cities.CityTierSystem.FindGameType("MetaType") ?? FindTypeByName("MetaType");
                if (_tMetaType != null)
                {
                    try { _metaNone = Enum.Parse(_tMetaType, "None"); } catch { _metaNone = null; }
                }
                Type tSel = ZongFaZhiExt.Cities.CityTierSystem.FindGameType("SelectedMetas") ?? FindTypeByName("SelectedMetas");
                if (tSel != null) _fiSelectedWar = tSel.GetField("selected_war", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }
            catch (Exception e) { ExtLog.Debug("Peace.EnsureUI: " + e.Message); }
            if (_miShowStatRow != null) _uiReflected = true;   // 拿不到就下次再试（开局早期 UI 类型可能未就绪）
        }

        private static War GetWindowWar(object pWindow)
        {
            try
            {
                if (_fiSelectedWar != null)
                {
                    object v = _fiSelectedWar.GetValue(null);
                    War w = v as War;
                    if (w != null) return w;
                }
            }
            catch { }
            try
            {
                MethodInfo m = pWindow.GetType().GetMethod("get_meta_object", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null) return m.Invoke(pWindow, null) as War;
            }
            catch { }
            return null;
        }

        private static void AddRow(object pWindow, string pLabel, string pValue, string pColor)
        {
            try
            {
                if (_miShowStatRow == null || pWindow == null) return;
                ParameterInfo[] ps = _miShowStatRow.GetParameters();
                object[] args = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    Type pt = ps[i].ParameterType;
                    if (i == 0) args[i] = pLabel;
                    else if (i == 1) args[i] = pValue;
                    else if (i == 2) args[i] = pColor ?? string.Empty;
                    else if (_tMetaType != null && pt == _tMetaType) args[i] = _metaNone;
                    else if (pt == typeof(long)) args[i] = 0L;
                    else if (pt == typeof(bool)) args[i] = (i == 5);
                    else if (pt == typeof(string)) args[i] = (i == 6 ? "iconWar" : string.Empty);
                    else args[i] = null;
                }
                _miShowStatRow.Invoke(pWindow, args);
                _rowsOk++;
            }
            catch (Exception e) { ExtLog.Debug("Peace.AddRow: " + e.Message); }
        }

        private static int _rowsOk;
        private static bool _uiLogged;

        private static void WarRowsPostfix(object __instance)
        {
            try
            {
                if (!Enabled || __instance == null) return;
                EnsureUI();
                if (_miShowStatRow == null) return;
                War w = GetWindowWar(__instance);
                if (w == null || w.isTotalWar()) return;

                bool ended = false;
                try { ended = w.hasEnded(); } catch { ended = false; }

                if (ended)
                {
                    int tier = 0;
                    try { w.data.get(KeyTreatyTier, out tier, 0); } catch { tier = 0; }
                    if (tier <= 0) return;
                    string tn = "";
                    try { w.data.get(KeyTierName, out tn, ""); } catch { tn = ""; }
                    if (string.IsNullOrEmpty(tn)) tn = TierName(tier);
                    AddRow(__instance, "和约条款", tn, "FFD966");
                    int paid = 0;
                    try { w.data.get(KeyTreatyPaid, out paid, 0); } catch { paid = 0; }
                    if (paid > 0) AddRow(__instance, "赔款", paid + " gold", "FFD966");
                    string city = "";
                    try { w.data.get(KeyCededCity, out city, ""); } catch { city = ""; }
                    if (!string.IsNullOrEmpty(city)) AddRow(__instance, "割城", city, "FFD966");
                    string subj = "";
                    try { w.data.get(KeySubjectName, out subj, ""); } catch { subj = ""; }
                    if (!string.IsNullOrEmpty(subj)) AddRow(__instance, "称臣", subj, "FFD966");
                    return;
                }

                Kingdom ma = null;
                try { ma = w.getMainAttacker(); } catch { ma = null; }
                if (ma == null || !MoneyDiplomacySystem.Alive(ma)) return;
                float score = Score(w, ma);
                int gap = Mathf.RoundToInt(Mathf.Abs(score));
                string sTxt; string col;
                if (gap < 5) { sTxt = "势均力敌"; col = "D8D8D8"; }
                else if (score > 0f) { sTxt = $"攻方占优 +{gap}"; col = "FFD966"; }
                else { sTxt = $"守方占优 +{gap}"; col = "9FD3E8"; }
                AddRow(__instance, "战果", sTxt, col);

                int age = 0; try { age = w.getAge(); } catch { age = 0; }
                if (age < MinYears) AddRow(__instance, "和谈", $"开战 {age} 年（满 {MinYears} 年方可谈和）", "D8D8D8");
                else AddRow(__instance, "可谈和约", $"{TierName(TierOf(gap))}（战果 {gap}）", "9FD3E8");
                if (!_uiLogged && _rowsOk > 0)
                {
                    _uiLogged = true;
                    ExtLog.Info("Peace: 战争窗口行已显示（战果/可谈和约/条款）");
                }
            }
            catch (Exception e) { SafetyGuard.Fail("和平界面", e); ExtLog.Debug("Peace.WarRowsPostfix: " + e.Message); }
        }

        // ═══════════ 中文数字（赔款） ═══════════

        private static string Cn(int v)
        {
            return MoneyDiplomacySystem.CnNum(v);
        }
    }
}
