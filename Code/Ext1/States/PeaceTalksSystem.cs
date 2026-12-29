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
    ///   · 四档条约（gap = |score|，2026-12-24 重调）：<20 白和；≥20 赔款；≥35 赔款+割城；≥60 赔款+称臣
    ///   · 战争目标（2026-12-24）：可谈时按力比定目标（≥1.6且敌≥3城→称臣；≥1.2→割城；否则赔款）；
    ///       未达高档目标时，只要仍强于对方/伤亡&lt;50%/敌≥2城，最多坚持称臣8年或割城6年，期满按现有档收手。
    ///       占城 finishCapture 后即时 TrySettleWar，不等年底；败国零城单列「全境征服」不计白和。
    ///   · 赔款：一次性 = 败者国库 20% + 每城库存金 20%（割城/称臣档 30%）→ 胜者（无分期 → 无违约）
    ///   · 割城：割 1 座非首都城给胜者（优先邻接胜者的，否则离胜者首都最近的）
    ///   · 称臣：败国成为胜国「称臣国」：15 年内不得对宗主宣战、每年岁贡（可动用 5%）；到期/宗主亡自动解除
    ///   · 写完 war.data（条约档/赔款/割城/称臣）→ 战争窗口显示：战果、可谈和约；战后显示条款/赔款/割城
    ///   · 仍走原版 endWar；若 endWar 之后 hasEnded() 仍 false → 兜底收场（防「和约写了、仗还在」）
    ///
    /// 日志：`Peace: [A] 请成于 [B]：赔款 N、割 X 城、称臣（战 N 年，战果分 ±M）`
    /// 统计：MoneyDiag 末尾 `和约 N（白和 a/赔款 b/割城 c/称臣 d），灭国 e 场（不计和约）…`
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
        // ── 条约档位（gap）：2026-12-24 调整，匹配小国实际可得失城分与战争目标 ──
        public const int TierReparations = 20;
        public const int TierCession = 35;
        public const int TierSubmission = 60;
        // ── 赔款 ──
        public const int RepRate = 20;            // 赔款档 20%
        public const int CessionExtraRate = 10;   // 割城/称臣档 +10% = 30%
        // ── 称臣 ──
        public const int SubjectYears = 15;        // 称臣/和约期限（年）
        public const int TributeRate = 5;          // 岁贡 = 可动用金 × 5%
        // ── 最短开战年数（与旧 PEACE_MIN_YEARS=3 一致）──
        public const int MinYears = 3;

        public const int TreatyWhite = 1, TreatyReparations = 2, TreatyCession = 3, TreatySubmissionV = 4;
        public const int TreatyConquest = 5;   // 非四档条约：败国已零城，全境征服；不计白和/和约统计

        // ── 2026-12-24 战争目标（胜方先定目标，达标或坚持期满才收手）──
        public const string KeyAimTier = "ext1_war_aim_tier";
        public const string KeyAimSide = "ext1_war_aim_side";
        public const int AimHoldCessionYears = 6;
        public const int AimHoldSubmissionYears = 8;
        public const float AimSubmissionRatio = 1.6f;
        public const float AimCessionRatio = 1.2f;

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

        public static int Treaties, T_White, T_Reparations, T_Cession, T_Submission, T_Conquest, T_CededCities, T_TributePaid;

        public static void Reset()
        {
            Treaties = T_White = T_Reparations = T_Cession = T_Submission = T_Conquest = T_CededCities = T_TributePaid = 0;
        }

        public static string Stat()
        {
            return $"和约 {Treaties}（白和 {T_White}/赔款 {T_Reparations}/割城 {T_Cession}/称臣 {T_Submission}），灭国 {T_Conquest} 场（不计和约），割城 {T_CededCities} 座，岁贡 {T_TributePaid} gold";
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

            try
            {
                MethodInfo cap = AccessTools.Method(typeof(City), "finishCapture", new[] { typeof(Kingdom) });
                if (cap != null)
                {
                    pHarmony.Patch(cap, postfix: new HarmonyMethod(typeof(PeaceTalksSystem), nameof(OnCityCaptured)));
                    ExtLog.Info("Peace: 已挂 City.finishCapture（占城后即时结算，不等年底）");
                }
                else ExtLog.Warn("Peace: 未找到 City.finishCapture（即时结算不装）");
            }
            catch (Exception e) { ExtLog.Warn("Peace: finishCapture 挂载失败 " + e.Message); }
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
            float losses = LossRatio(w, k);
            return Mathf.Max(0f, ExpectBase - age * ExpectYear - losses * ExpectLoss);
        }

        private static float LossRatio(War w, Kingdom k)
        {
            bool att = true; try { att = w.isAttacker(k); } catch { att = true; }
            int dead = 0, alive = 0;
            try { dead = att ? w.getDeadAttackers() : w.getDeadDefenders(); alive = att ? w.countAttackersWarriors() : w.countDefendersWarriors(); } catch { }
            return (dead + alive) > 0 ? dead / (float)(dead + alive) : 0f;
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
            case TreatyConquest: return "灭国（全境征服）";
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
                    TrySettleWar(wars[i], pYear);
                }
            }
            catch (Exception e)
            {
                SafetyGuard.Fail("和平", e);
                ExtLog.Debug("PeaceTalks.Tick: " + e.Message);
            }
        }

        /// <summary>年度 Tick 与占城 postfix 共用：判断单场战争是否该签约，或胜方是否仍坚持更高目标。</summary>
        private static bool TrySettleWar(War w, int pYear)
        {
            try
            {
                if (w == null || w.hasEnded() || w.isTotalWar()) return false;
                if (AlreadyTreaty(w)) return false;

                int age = 0; try { age = w.getAge(); } catch { age = 0; }
                if (age < MinYears) return false;

                Kingdom ma = null, md = null;
                try { ma = w.getMainAttacker(); md = w.getMainDefender(); } catch { }
                if (ma == null || md == null || ReferenceEquals(ma, md)) return false;
                if (!MoneyDiplomacySystem.Alive(ma) || !MoneyDiplomacySystem.Alive(md)) return false;

                float score = Score(w, ma);
                Kingdom winner = score >= 0f ? ma : md;
                Kingdom loser = score >= 0f ? md : ma;
                float gapRaw = Mathf.Abs(score);
                int gap = Mathf.RoundToInt(gapRaw);
                float exp = Expectation(w, winner);

                // 2026-12-24：战争目标——强者不拿够高目标不轻易收手；有期限、须仍有胜势、伤亡<50%、败方留至少2城。
                int aimTier = EnsureAim(w, winner, loser);
                int aimGap = AimGap(aimTier);
                if (aimTier >= TreatyCession && gap < aimGap)
                {
                    float pw = 0f, pl = 0f;
                    try { pw = MoneyDiplomacySystem.PowerOf(winner); pl = MoneyDiplomacySystem.PowerOf(loser); } catch { }
                    float ratio = pl > 0.001f ? pw / pl : (pw > 0.001f ? 99f : 1f);
                    float loss = LossRatio(w, winner);
                    int lc = 0; try { lc = loser.countCities(); } catch { lc = 0; }
                    int holdLimit = AimHoldYears(aimTier);
                    bool canPress = lc >= 2 && age < holdLimit && pw >= pl && loss < 0.5f;
                    if (canPress)
                    {
                        ExtLog.Info($"PeaceAim: [{winner.name}→{loser.name}] gap {gap}/{aimGap}，战 {age} 年，力比 {ratio:0.00}，伤亡 {loss * 100f:0}% → 仍求{TierName(aimTier)}");
                        return false;
                    }
                    if (gapRaw >= exp)
                    {
                        string why = lc < 2 ? "败者仅余一城，无可割" : (age >= holdLimit ? "坚持期已满" : (pw < pl ? "胜势不再" : "伤亡过半"));
                        ExtLog.Info($"PeaceAim: [{winner.name}→{loser.name}] gap {gap}/{aimGap}，战 {age} 年 → {why}，按当前战果收手");
                    }
                }

                if (gapRaw < exp) return false;          // 胜方还没打够 / 没打疼 → 继续打
                Settle(w, pYear, winner, loser, gap);
                return true;
            }
            catch (Exception e) { SafetyGuard.Fail("和平", e); ExtLog.Debug("PeaceTalks.war: " + e.Message); return false; }
        }

        private static int AimGap(int pAimTier)
        {
            if (pAimTier >= TreatySubmissionV) return TierSubmission;
            if (pAimTier >= TreatyCession) return TierCession;
            return TierReparations;
        }

        private static int AimHoldYears(int pAimTier)
        {
            if (pAimTier >= TreatySubmissionV) return AimHoldSubmissionYears;
            if (pAimTier >= TreatyCession) return AimHoldCessionYears;
            return 0;
        }

        /// <summary>第一次进入可谈阶段（或胜方换边）时定战争目标：强胜方争更高档，否则只求赔款。</summary>
        private static int EnsureAim(War w, Kingdom winner, Kingdom loser)
        {
            long wid = winner.getID();
            int oldTier = 0; long oldSide = -1L;
            try { w.data.get(KeyAimTier, out oldTier, 0); } catch { oldTier = 0; }
            try { w.data.get(KeyAimSide, out oldSide, -1L); } catch { oldSide = -1L; }
            if (oldSide == wid && oldTier >= TreatyReparations && oldTier <= TreatySubmissionV) return oldTier;

            int lc = 0; try { lc = loser.countCities(); } catch { lc = 0; }
            float pw = 0f, pl = 0f;
            try { pw = MoneyDiplomacySystem.PowerOf(winner); pl = MoneyDiplomacySystem.PowerOf(loser); } catch { }
            float ratio = pl > 0.001f ? pw / pl : (pw > 0.001f ? 99f : 1f);
            int aim = TreatyReparations;
            if (lc >= 3 && ratio >= AimSubmissionRatio) aim = TreatySubmissionV;
            else if (lc >= 3 && ratio >= AimCessionRatio) aim = TreatyCession;
            try { w.data.set(KeyAimTier, aim); w.data.set(KeyAimSide, wid); } catch { }
            ExtLog.Info($"PeaceAim: [{winner.name}→{loser.name}] 力比 {ratio:0.00}，败方 {lc} 城 → 目标{TierName(aim)}（{AimGap(aim)}）");
            return aim;
        }

        /// <summary>2026-12-24：占城一结束就立即尝试结算相关战争，避免战果刚够却等到年底城已丢光。</summary>
        private static void OnCityCaptured(City __instance, Kingdom __0)
        {
            try
            {
                if (!Enabled || !SafetyGuard.On("和平")) return;
                if (World.world == null || World.world.kingdoms == null) return;
                int year = 0; try { year = Date.getCurrentYear(); } catch { year = 0; }
                if (year <= 0) return;
                List<War> wars = MoneyDiplomacySystem.ActiveWarList();
                for (int i = 0; i < wars.Count; i++) TrySettleWar(wars[i], year);
            }
            catch (Exception e) { SafetyGuard.Fail("和平", e); ExtLog.Debug("PeaceTalks.finishCapture: " + e.Message); }
        }

        // ═══════════ 缔约 ═══════════

        /// <summary>败国已零城：全境征服是独立结局，不冒充四档谈判、不计白和。</summary>
        private static void SettleConquest(War w, int pYear, Kingdom winner, Kingdom loser, int pGap)
        {
            if (w == null || winner == null || loser == null || ReferenceEquals(winner, loser)) return;
            bool attackersWin = false;
            try { attackersWin = w.isAttacker(winner); } catch { attackersWin = false; }
            try { w.data.set(KeyTreatyTier, TreatyConquest); } catch { }
            try { w.data.set(KeyWinSide, attackersWin ? 1 : 0); } catch { }
            try { w.data.set(KeyGap, pGap); } catch { }
            try { w.data.set(KeyTreatyPaid, 0); } catch { }
            try { w.data.set(KeyTierName, TierName(TreatyConquest)); } catch { }
            T_Conquest++;
            EndWarSafe(w, attackersWin ? WarWinner.Attackers : WarWinner.Defenders);

            // 若胜方此前是旧败国，这次全境征服也算雪耻；没有新条约屈辱（败国已无城）。
            try { GrudgeSystem.NoteSettlement(w, winner, loser, false, false, false, true, pYear); }
            catch (Exception e) { ExtLog.Debug("Peace.grudge conquest: " + e.Message); }

            string wn = winner.name ?? "?", ln = loser.name ?? "?";
            ExtLog.Info($"Peace: [{ln}] 为 [{wn}] 所灭：全境征服（战 {SafeAge(w)} 年，战果分 ±{pGap}；不计和约/白和）");
            try { Ext1Chronicle.Log(winner, "war", $"{wn}灭{ln}。"); }
            catch (Exception e) { ExtLog.Debug("Peace.chronicle conquest: " + e.Message); }
        }

        private static void Settle(War w, int pYear, Kingdom winner, Kingdom loser, int pGap)
        {
            if (w == null || winner == null || loser == null || ReferenceEquals(winner, loser)) return;

            bool attackersWin = false;
            try { attackersWin = w.isAttacker(winner); } catch { attackersWin = false; }

            int tier = TierOf(pGap);
            int loserCities = 0; try { loserCities = loser.countCities(); } catch { loserCities = 0; }
            // 2026-12-24：败者已零城不再冒充白和，单列「灭国（全境征服）」。
            if (loserCities <= 0)
            {
                SettleConquest(w, pYear, winner, loser, pGap);
                return;
            }
            // 实际可割性先验：进入割城档却没有可割的非首都城，只能降为赔款（不能挂虚名割城）。
            if (tier == TreatyCession)
            {
                City available = null;
                try { available = PickCessionCity(loser, winner); } catch { available = null; }
                if (available == null) tier = TreatyReparations;
            }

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

            // 2026-12-24：按实际落地分档（不把失败的割城/称臣算进对应档或国耻）。
            if (tier == TreatyCession && ceded == null)
                tier = paid > 0 ? TreatyReparations : TreatyWhite;
            if (tier == TreatySubmissionV && !submitted)
                tier = ceded != null ? TreatyCession : (paid > 0 ? TreatyReparations : TreatyWhite);
            try { w.data.set(KeyTreatyTier, tier); } catch { }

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

            // 2026-12-24：战败屈辱 → 方向性国耻账（只记败国→胜国；不改对称好感）。
            try { GrudgeSystem.NoteSettlement(w, winner, loser, paid > 0, ceded != null, submitted, tier != TreatyWhite, pYear); }
            catch (Exception e) { ExtLog.Debug("Peace.grudge: " + e.Message); }

            // 日志 + 史
            string wn = winner.name ?? "?", ln = loser.name ?? "?";
            string extras = "";
            if (paid > 0) extras += $"赔款 {paid} gold";
            if (ceded != null) extras += (extras.Length > 0 ? "、" : "") + $"割让{ceded.name}";
            if (submitted) extras += (extras.Length > 0 ? "、" : "") + "称臣（岁贡）";
            if (extras.Length == 0)
            {
                if (tier == TreatyWhite && pGap >= 20) extras = "败者无金可赔、无可割之城 → 白和";
                else extras = "无赔款";
            }

            ExtLog.Info($"Peace: [{ln}] 请成于 [{wn}]：{tName}（{extras}；战 {SafeAge(w)} 年，战果分 ±{pGap}；和约至 {until} 年）");
            try
            {
                string classical;
                if (tier == TreatyWhite) classical = pGap >= 20 ? $"{ln}与{wn}罢兵；{ln}无金可输，亦无可割之城。" : $"{ln}与{wn}罢兵，各守旧疆。";
                else if (tier == TreatyCession && ceded != null) classical = paid > 0 ? $"{ln}请成于{wn}，输金{Cn(paid)}、割让{ceded.name}，和约{MoneyDiplomacySystem.TRUCE_YEARS}年。" : $"{ln}请成于{wn}，无金可输，割让{ceded.name}以抵，和约{MoneyDiplomacySystem.TRUCE_YEARS}年。";
                else if (submitted) classical = $"{ln}请成于{wn}，输金{Cn(paid)}" + (ceded != null ? $"、割让{ceded.name}" : "") + $"，称臣纳贡，岁输金币，约{SubjectYears}年。";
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
                    // 2026-12-29: Ext1 custom treaty rows use our own icon. Game showStatRow prepends
                    // "ui/Icons/" to argument 7, so this relative id maps to ext1_custom/iconExt1Treaty.
                    else if (pt == typeof(string)) args[i] = (i == 6 ? "ext1_custom/iconExt1Treaty" : string.Empty);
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
                    AddRow(__instance, tier == TreatyConquest ? "结局" : "和约条款", tn, "FFD966");
                    int paid = 0;
                    try { w.data.get(KeyTreatyPaid, out paid, 0); } catch { paid = 0; }
                    if (paid > 0) AddRow(__instance, "赔款", paid + " gold", "FFD966");
                    string city = "";
                    try { w.data.get(KeyCededCity, out city, ""); } catch { city = ""; }
                    if (!string.IsNullOrEmpty(city)) AddRow(__instance, "割城", city, "FFD966");
                    string subj = "";
                    try { w.data.get(KeySubjectName, out subj, ""); } catch { subj = ""; }
                    if (!string.IsNullOrEmpty(subj)) AddRow(__instance, "称臣", subj, "FFD966");
                    int grudge = 0;
                    try { w.data.get(GrudgeSystem.KeyTreatyHumiliation, out grudge, 0); } catch { grudge = 0; }
                    int grudgeAfter = 0;
                    try { w.data.get(GrudgeSystem.KeyTreatyGrudgeAfter, out grudgeAfter, 0); } catch { grudgeAfter = 0; }
                    if (grudge > 0)
                        AddRow(__instance, "屈辱", $"败者 +{grudge}，累计 {grudgeAfter}（{GrudgeSystem.Label(grudgeAfter)}）", "E6A86A");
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
                int aim = 0;
                try { w.data.get(KeyAimTier, out aim, 0); } catch { aim = 0; }
                if (aim >= TreatyCession) AddRow(__instance, "战争目标", $"{TierName(aim)}（{AimGap(aim)}）", "E6A86A");
                try
                {
                    Kingdom md = w.getMainDefender();
                    int ga = 0, gd = 0;
                    if (md != null) { ga = GrudgeSystem.Get(ma, md); gd = GrudgeSystem.Get(md, ma); }
                    if (ga > 0 || gd > 0)
                        AddRow(__instance, "旧怨", $"攻方国耻 {ga} · 守方国耻 {gd}", "E6A86A");
                }
                catch { }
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
