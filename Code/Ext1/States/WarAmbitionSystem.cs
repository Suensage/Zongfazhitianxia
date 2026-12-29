using System;
using System.Collections.Generic;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 大国野心 / 边衅（2026-12-18）：补「后期大国之间太少打仗」。
    ///
    /// 每年一次（由 MoneyDiplomacySystem.Tick 调用），条件：
    ///   · 后期：年 ≥ MIN_YEAR(70)，攻方 ≥ MIN_CITIES(4) 城，非殖民地，当前不在战争中
    ///   · 攻方战力 ≥ 目标 × RATIO(1.4)（明显强于对方）、好感分数 ≤ SCORE_MAX(35)（不友好）
    ///   · 目标不是盟友、不在和约期、与攻方同大区或相邻大区（与 WarRegion 前缀同口径）
    ///   · 每国冷却 COOLDOWN(6) 年，每年全球至多 MAX_PER_YEAR(1) 起，按 CHANCE(8%) 掷骰
    ///   · 2026-12-24 国耻：普通可选目标里优先旧仇；另开「复仇」候选（不用年≥70/4城/强1.4倍），
    ///     需国耻≥30、实力≥对方75%、非盟友/和约期内/不在战、仍受大区限制，概率 min(10%, 国耻/1000)。
    /// 走 World.world.diplomacy.startWar（WarTypeLibrary.normal）→ 仍然过和约/大区/好感/殖民地各前缀。
    ///
    /// 日志：`Ambition: [攻]（城 N，力 X）衅于 [守]（力 Y；关系分数 S）→ 宣战`
    /// </summary>
    internal static class WarAmbitionSystem
    {
        public static bool Enabled = true;
        public const int MIN_YEAR = 70;
        public const int MIN_CITIES = 4;
        public const float RATIO = 1.40f;
        public const int SCORE_MAX = 35;
        public const float CHANCE = 0.08f;
        public const int COOLDOWN = 6;
        public const int MAX_PER_YEAR = 1;
        public const string KeyLastYear = "ext1_ambition_last_year";

        public static int Declared, Considered, RevengeDeclared;
        private static readonly Dictionary<long, int> _lastYear = new Dictionary<long, int>();

        public static void Reset()
        {
            Declared = Considered = RevengeDeclared = 0;
            _lastYear.Clear();
        }

        public static string Stat()
        {
            return $"野心宣战 {Declared} 起（含国耻复仇 {RevengeDeclared}；评估 {Considered} 国次）";
        }

        public static void Tick(int pYear)
        {
            if (!Enabled) return;
            if (!SafetyGuard.On("野心宣战")) return;
            try
            {
                if (World.world == null || World.world.kingdoms == null) return;
                List<Kingdom> ks = World.world.kingdoms.list;
                if (ks == null || ks.Count < 2) return;
                int declaredThisYear = 0;

                for (int i = 0; i < ks.Count && declaredThisYear < MAX_PER_YEAR; i++)
                {
                    Kingdom k = ks[i];
                    if (!Alive(k)) continue;
                    int ck; float pk;
                    if (!TryInfo(k, out ck, out pk)) continue;
                    try { if (StateKindSystem.GetKind(k) == StateKind.Colony) continue; } catch { }
                    try { if (World.world.wars.hasWars(k)) continue; } catch { }

                    int last = 0;
                    if (!_lastYear.TryGetValue(k.getID(), out last))
                    {
                        last = 0;
                        try { k.data.get(KeyLastYear, out last, 0); } catch { last = 0; }
                    }
                    if (last > pYear) last = 0;                        // 新世界/读档回卷
                    if (last > 0 && pYear - last < COOLDOWN) continue;

                    Kingdom best = null;
                    float bestPow = 0f;
                    int bestScore = 0;
                    int bestGrudge = 0;
                    bool normalEligible = pYear >= MIN_YEAR && ck >= MIN_CITIES && ks.Count >= 4;
                    if (normalEligible)
                    {
                        Considered++;
                        for (int j = 0; j < ks.Count; j++)
                        {
                            Kingdom target = ks[j];
                            if (target == null || ReferenceEquals(target, k) || !Alive(target)) continue;
                            int ct; float pt;
                            if (!TryInfo(target, out ct, out pt)) continue;
                            if (pt <= 0f || pk < pt * RATIO) continue;
                            if (OpinionSystem.IsAlly(k, target)) continue;
                            int sc = 99;
                            try { sc = OpinionSystem.GetScore(k, target); } catch { sc = 99; }
                            if (sc > SCORE_MAX) continue;
                            if (IsTruce(k, target, pYear)) continue;
                            try { if (!ZongFaZhiExt.Cities.WarRegionRestriction.CanDeclare(k, target)) continue; } catch { }

                            int g = 0;
                            try { g = GrudgeSystem.Get(k, target); } catch { g = 0; }
                            bool take = false;
                            if (best == null) take = true;
                            else if (g > 0)
                            {
                                if (bestGrudge == 0) take = true;
                                else if (g > bestGrudge) take = true;
                                else if (g == bestGrudge && pt > bestPow) take = true;
                            }
                            else if (bestGrudge == 0 && pt > bestPow) take = true;
                            if (take) { bestPow = pt; best = target; bestScore = sc; bestGrudge = g; }
                        }
                    }

                    bool declared = false;
                    Kingdom skipTarget = null;
                    if (best != null)
                    {
                        float chance = CHANCE * (1f + bestGrudge / 100f);
                        float roll = 1f;
                        try { roll = UnityEngine.Random.value; } catch { roll = 1f; }
                        if (roll < chance)
                            declared = Declare(k, best, pYear, ck, pk, bestPow, bestScore, bestGrudge, false);
                        else skipTarget = best;
                    }
                    if (!declared)
                    {
                        float revPow = 0f; int revGrudge = 0;
                        Kingdom rev = FindRevengeTarget(k, pYear, pk, skipTarget, out revPow, out revGrudge);
                        if (rev != null)
                        {
                            float chance = GrudgeSystem.RevengeChance(revGrudge);
                            float roll = 1f;
                            try { roll = UnityEngine.Random.value; } catch { roll = 1f; }
                            if (roll < chance)
                                declared = Declare(k, rev, pYear, ck, pk, revPow, 0, revGrudge, true);
                        }
                    }
                    if (declared) declaredThisYear++;
                }
            }
            catch (Exception e) { SafetyGuard.Fail("野心宣战", e); ExtLog.Debug("WarAmbitionSystem.Tick: " + e.Message); }
        }

        private static bool Declare(Kingdom k, Kingdom target, int pYear, int pCities, float pPow,
                                    float pTargetPow, int pScore, int pGrudge, bool pRevenge)
        {
            try
            {
                WarTypeAsset wt = WarTypeLibrary.normal != null ? WarTypeLibrary.normal : WarTypeLibrary.spite;
                World.world.diplomacy.startWar(k, target, wt, false);
            }
            catch (Exception e) { ExtLog.Debug("Ambition.startWar: " + e.Message); return false; }

            Declared++;
            if (pRevenge) RevengeDeclared++;
            _lastYear[k.getID()] = pYear;
            try { k.data.set(KeyLastYear, pYear); } catch { }
            if (pRevenge)
                ExtLog.Info($"Ambition(复仇): [{k.name}]（城 {pCities}，力 {pPow:0}）以国耻 {pGrudge} 伐 [{target.name}]（力 {pTargetPow:0}）→ 宣战");
            else
                ExtLog.Info($"Ambition: [{k.name}]（城 {pCities}，力 {pPow:0}）衅于 [{target.name}]（力 {pTargetPow:0}；关系分数 {pScore}" + (pGrudge > 0 ? $"；旧怨国耻 {pGrudge}" : "") + "）→ 宣战");
            return true;
        }

        /// <summary>国耻复仇候选：不足30不列；实力≥对方75%；仍须非盟友、无和约、过地区限制。</summary>
        private static Kingdom FindRevengeTarget(Kingdom k, int pYear, float pk, Kingdom pSkip,
                                                 out float pPow, out int pGrudge)
        {
            pPow = 0f; pGrudge = 0;
            List<Kingdom> ks = null;
            try { ks = World.world.kingdoms.list; } catch { return null; }
            if (ks == null) return null;
            Kingdom best = null;
            for (int j = 0; j < ks.Count; j++)
            {
                Kingdom target = ks[j];
                if (target == null || ReferenceEquals(target, k) || ReferenceEquals(target, pSkip) || !Alive(target)) continue;
                int g = 0;
                try { g = GrudgeSystem.Get(k, target); } catch { g = 0; }
                if (g < GrudgeSystem.RevengeThreshold) continue;
                if (g < pGrudge) continue;
                if (OpinionSystem.IsAlly(k, target)) continue;
                if (IsTruce(k, target, pYear)) continue;
                try { if (!ZongFaZhiExt.Cities.WarRegionRestriction.CanDeclare(k, target)) continue; } catch { }
                int ct; float pt;
                if (!TryInfo(target, out ct, out pt)) continue;
                if (pt <= 0f || pk < pt * GrudgeSystem.RevengePowerRatio) continue;
                if (best == null || g > pGrudge || (g == pGrudge && pt > pPow))
                {
                    best = target; pPow = pt; pGrudge = g;
                }
            }
            return best;
        }

        private static bool Alive(Kingdom k)
        {
            try { return k != null && k.data != null && !k.isRekt() && k.isAlive(); } catch { return false; }
        }

        private static bool TryInfo(Kingdom k, out int pCities, out float pPow)
        {
            pCities = 0; pPow = 0f;
            try
            {
                var cs = k.cities;
                if (cs == null) return false;
                int pop = 0, war = 0, gold = 0;
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive() || c.kingdom != k) continue; } catch { continue; }
                    pCities++;
                    try { pop += c.getPopulationPeople(); } catch { }
                    try { war += c.countWarriors(); } catch { }
                    try { gold += c.getResourcesAmount("gold"); } catch { }
                }
                pPow = war * 2f + pop * 0.2f + gold / 100f;
                return pCities > 0;
            }
            catch { return false; }
        }

        private static bool IsTruce(Kingdom a, Kingdom b, int pYear)
        {
            int ua = 0, ub = 0;
            try { a.data.get(MoneyDiplomacySystem.KeyTruce + b.getID(), out ua, 0); } catch { }
            try { b.data.get(MoneyDiplomacySystem.KeyTruce + a.getID(), out ub, 0); } catch { }
            return Math.Max(ua, ub) >= pYear;
        }
    }
}
