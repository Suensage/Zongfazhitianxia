using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.States;
using ZongFaZhiExt.Chronicle;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 需求24（2026-12-15）：据点哗变（军屯兵变）。
    ///
    /// 据点 = 军屯（驻军 20 + 屯民 10 + 王国每年拨粮 60）。都尉 = 驻军队长，太守 = city.leader。
    /// 军心（0~100）低落 + 都尉性格/心情 → 兵变。
    ///
    /// ═══ 军心 ═══
    ///   初始 55（新建 50）；每年更新一次，单年变化封顶 ±25。
    ///   因素：粮、驻军满员、被劫掠、战事、无王、财政、屯民超限、繁荣、都尉幸福度、
    ///         与太守关系（夫妻/挚友/同族 → +8）、与国王同族（+4）、都尉忠贞/贪婪微调。
    ///
    /// ═══ 触发 ═══
    ///   军心 < 50 时开始有概率：p = ((50-军心)/50)^2 × 0.55 × 性格系数 × 心情系数；
    ///   军心 < 20 至少 45%；封顶 85%；每据点每年一次判定；触发后冷却 2 年。
    ///   都尉与太守是**夫妻 / 挚友 / 同氏族** → 视为「同谋」（不杀太守，一起割据/联名请饷）。
    ///
    /// ═══ 结果 ═══
    ///   A 请饷（军心 ≥ 35 且 都尉非激进；或同谋但军心尚可）：求金 → 王国应/拒（国富 ≥ 30 应）。
    ///   C 割据（其余 / 军心 < 35 / 激进都尉）：都尉杀太守（同谋则不杀）→ makeOwnKingdom 据城自立；
    ///     据点经 StrongholdSystem.MakeOwnKingdomPrefix 自动转普通农耕城（不会成无地之国）。
    ///   D 投敌（军心 < 22 且 有敌国 且 贪婪/多疑/叛逆）：据点献于敌国。
    ///   E 兵溃（军心 < 15 且 非激进）：驻军逃散 1/3 → 迁往同国他城。
    ///
    /// 普通城仍走 MilitaryOfficerRebellion（归化度 + 决斗）；据点不走那套。
    /// ═══
    /// </summary>
    internal static class StrongholdMutiny
    {
        public static bool Enabled = true;

        // ── 存档键（city.data）──
        public const string KeyMorale = "ext1_sm_morale";
        public const string KeyOwner = "ext1_sm_owner";
        public const string KeyCool = "ext1_sm_cool";
        public const string KeyAsk = "ext1_sm_ask";
        public const string KeyRefuse = "ext1_sm_refuse";
        public const string KeyLastYear = "ext1_sm_last_year";

        // ── 参数 ──
        public const int MORALE_INIT = 55;
        public const int MORALE_MIN = 0;
        public const int MORALE_MAX = 100;
        /// <summary>军心低于此值才开始有哗变概率。</summary>
        public const int MORALE_FLOOR = 50;
        /// <summary>军心 0 时的基准年概率。</summary>
        public const float BASE_CHANCE = 0.55f;
        /// <summary>军心低于此值时概率下限（保底）。</summary>
        public const int LOW_MORALE = 20;
        public const float LOW_MORALE_CHANCE = 0.45f;
        /// <summary>触发后冷却年数。</summary>
        public const int COOLDOWN_YEARS = 2;
        /// <summary>同一据点请饷最小间隔。</summary>
        public const int ASK_COOLDOWN_YEARS = 3;
        /// <summary>军心 ≥ 此值 → 请饷；低于 → 兵变。</summary>
        public const int ASK_MORALE_MIN = 35;
        /// <summary>军心低于此值且都尉非激进 → 兵溃。</summary>
        public const int DESERT_MORALE_MAX = 15;

        // ── 统计 ──
        public static int Checks, AskSent, AskGranted, AskRefused, Seized, Conspired, Defected, Deserted;

        public static void Reset()
        {
            Checks = AskSent = AskGranted = AskRefused = Seized = Conspired = Defected = Deserted = 0;
        }

        // ═══════════ 入口：每年（StrongholdSystem.Tick 每据点调用）═══════════

        public static void Process(Kingdom pKingdom, City pCity, int pYear)
        {
            if (!Enabled || pKingdom == null || pCity == null || pCity.data == null) return;

            try
            {
                if (pKingdom.isRekt() || !pKingdom.isAlive()) return;
                if (StateKindSystem.GetCityKind(pCity) != StateKind.Stronghold) return;

                Actor officer = GetOfficer(pCity);
                Actor leader = null;
                try { leader = pCity.leader; } catch { }
                if (officer == null || officer.data == null || !officer.isAlive()) return;   // 无都尉 → 无哗变
                if (leader == null || leader.data == null || ReferenceEquals(officer, leader)) return;

                // 易主 → 重置军心
                long owner = 0L;
                try { owner = pKingdom.getID(); } catch { }
                long prevOwner = 0L;
                try { pCity.data.get(KeyOwner, out prevOwner, 0L); } catch { }
                int morale;
                if (prevOwner != owner || !HasMorale(pCity))
                {
                    morale = MORALE_INIT;
                    try { pCity.data.set(KeyOwner, owner); } catch { }
                    try { pCity.data.set(KeyLastYear, 0); } catch { }
                    try { pCity.data.set(KeyCool, 0); } catch { }
                    try { pCity.data.set(KeyAsk, 0); } catch { }
                    try { pCity.data.set(KeyRefuse, 0); } catch { }
                }
                else
                {
                    morale = GetMorale(pCity);
                }

                // 每年更新一次军心
                int lastYear = 0;
                try { pCity.data.get(KeyLastYear, out lastYear, 0); } catch { }
                if (lastYear != pYear)
                {
                    morale = UpdateMorale(pKingdom, pCity, officer, leader, morale, pYear);
                    try { pCity.data.set(KeyMorale, morale); } catch { }
                    try { pCity.data.set(KeyLastYear, pYear); } catch { }
                }

                // 诊断（每年一行）
                ExtLog.Info($"MutinyDiag: [{pCity.name}] 军心 {morale}/100（{MoraleLabel(morale)}；都尉 {officer.name}{TraitBrief(officer)}；与太守 {MilitaryOfficerRebellion.ConfidantLabel(officer, leader)}）");

                // 冷却
                int cool = 0;
                try { pCity.data.get(KeyCool, out cool, 0); } catch { }
                if (pYear < cool) return;

                float p = MutinyChance(morale, officer, leader, pKingdom);
                if (p <= 0f) return;

                Checks++;
                float roll = UnityEngine.Random.value;
                if (roll >= p) return;

                bool confidant = MilitaryOfficerRebellion.IsConfidant(officer, leader);
                bool radical = IsRadical(officer);

                // D 投敌：军心极低 + 有敌国 + 贪婪/多疑/叛逆 + 非 同谋
                if (!confidant && morale < 22
                    && (HasTrait(officer, "cn_covetous") || HasTrait(officer, "cn_suspicious") || HasTrait(officer, "cn_rebel")))
                {
                    if (DoDefect(pKingdom, pCity, officer, leader, morale)) return;
                }

                // A 请饷：军心尚可（≥35）且 都尉非激进
                if (morale >= ASK_MORALE_MIN && !radical)
                {
                    int lastAsk = 0;
                    try { pCity.data.get(KeyAsk, out lastAsk, 0); } catch { }
                    if (pYear - lastAsk >= ASK_COOLDOWN_YEARS)
                    {
                        DoAskPay(pKingdom, pCity, officer, leader, morale, confidant);
                        return;
                    }
                    // 请饷 冷却 未 到 → 直接 升级 兵变
                }

                // E 兵溃：军心极低 且 非激进
                if (morale < DESERT_MORALE_MAX && !radical)
                {
                    if (DoDesert(pKingdom, pCity, officer, leader, morale)) return;
                }

                // C 割据（同谋 → 太守为君；非 同谋 → 杀 太守）
                DoSeize(pKingdom, pCity, officer, leader, morale, confidant);
            }
            catch (Exception e)
            {
                ExtLog.Debug("StrongholdMutiny.Process: " + e.Message);
            }
        }

        // ═══════════ 军心 ═══════════

        public static int GetMorale(City pCity)
        {
            if (pCity == null || pCity.data == null) return MORALE_INIT;
            try
            {
                int m = MORALE_INIT;
                pCity.data.get(KeyMorale, out m, MORALE_INIT);
                return Mathf.Clamp(m, MORALE_MIN, MORALE_MAX);
            }
            catch { return MORALE_INIT; }
        }

        private static bool HasMorale(City pCity)
        {
            try
            {
                int m = int.MinValue;
                pCity.data.get(KeyMorale, out m, int.MinValue);
                return m != int.MinValue;
            }
            catch { return false; }
        }

        public static string MoraleLabel(int pMorale)
        {
            if (pMorale >= 65) return "高";
            if (pMorale >= 50) return "中";
            if (pMorale >= 35) return "低";
            return "急";
        }

        private static int UpdateMorale(Kingdom k, City c, Actor officer, Actor leader, int pMorale, int pYear)
        {
            try
            {
                // 新建 ≤1 年：军心不动（稳定期）
                int since = 0;
                try { c.data.get(StrongholdSystem.KeySince, out since, 0); } catch { }
                if (since > 0 && pYear - since <= 1) return pMorale;

                // 2026-12-16 改「目标值回归」：先按各因素算目标军心（50 为军屯常态），
                //   再每年向目标回归 35%（单年 ±25 封顶）。
                //   —— 原「直接加减」版本几乎全是正项，军心很快涨到 100（实测平均 94.6）→ 哗变永不触发。
                int target = 50;

                // ① 驻军满员
                int war = 0;
                try { war = c.countWarriors(); } catch { }
                int missing = StrongholdSystem.GARRISON_CAP - war;
                if (missing <= 2) target += 6;
                else target -= Math.Min(16, (missing / 4) * 4);

                // ② 粮
                int food = 0;
                try { food = c.countFoodTotal(); } catch { }
                if (food >= 60) target += 2;
                if (food >= 90) target += 2;

                // ③ 被劫掠
                int sacked = -1;
                try { c.data.get(RaidSystem.KeySackedYear, out sacked, -1); } catch { }
                if (sacked == pYear) target -= 12;

                // ④ 战事
                bool atWar = false;
                try { atWar = k.hasEnemies(); } catch { }
                if (atWar) target += 3;

                // ⑤ 无王
                bool hasKing = true;
                try { hasKing = k.hasKing(); } catch { }
                if (!hasKing) target -= 8;

                // ⑥ 财政
                if (TotalGold(k) < 20) target -= 5;

                // ⑦ 屯民超限
                int pop = 0;
                try { pop = c.getPopulationPeople(); } catch { }
                if (pop - war > StrongholdSystem.POP_MAX) target -= 3;

                // ⑧ 繁荣
                int pros = -1;
                try { c.data.get("ext1_econ_prosperity", out pros, -1); } catch { }
                if (pros >= 60) target += 3;
                else if (pros >= 0 && pros < 30) target -= 3;

                // ⑨ 都尉幸福度（原版心情）
                int hp = 50;
                try { hp = officer.getHappinessPercent(); } catch { }
                if (hp >= 70) target += 3;
                else if (hp < 30) target -= 6;

                // ⑩ 都尉性格（对军心的长期影响）
                if (HasTrait(officer, "cn_loyal")) target += 6;
                if (HasTrait(officer, "cn_orderly")) target += 3;
                if (HasTrait(officer, "cn_deliberate") || HasTrait(officer, "cn_merciful")
                    || HasTrait(officer, "cn_filial") || HasTrait(officer, "cn_strategist")) target += 2;
                if (HasTrait(officer, "cn_rebel")) target -= 8;
                if (HasTrait(officer, "evil") || HasTrait(officer, "cn_covetous")) target -= 6;
                if (HasTrait(officer, "bloodlust") || HasTrait(officer, "cn_domineering")) target -= 5;
                if (HasTrait(officer, "cn_risk_taking")) target -= 4;
                if (HasTrait(officer, "cn_suspicious")) target -= 2;

                // ⑪ 与太守关系（夫妻/挚友/同族）
                if (MilitaryOfficerRebellion.IsConfidant(officer, leader)) target += 6;

                // ⑫ 与国王同族
                Actor king = null;
                try { king = k.king; } catch { }
                if (king != null && MilitaryOfficerRebellion.SameClan(officer, king)) target += 3;

                if (target < 0) target = 0;
                if (target > 100) target = 100;

                int d = (int)Math.Round((target - pMorale) * 0.35);
                if (d > 25) d = 25;
                if (d < -25) d = -25;
                int nm = Mathf.Clamp(pMorale + d, MORALE_MIN, MORALE_MAX);
                if (d != 0) ExtLog.Debug($"Mutiny: [{c.name}] 军心 {pMorale} → {nm}（目标 {target}，{d:+#;-#;0}）");
                return nm;
            }
            catch { return pMorale; }
        }

        // ═══════════ 概率 ═══════════

        private static float MutinyChance(int pMorale, Actor officer, Actor leader, Kingdom k)
        {
            if (pMorale >= MORALE_FLOOR) return 0f;

            float t = (MORALE_FLOOR - pMorale) / (float)MORALE_FLOOR;
            float p = t * t * BASE_CHANCE;

            float mult = TraitChanceMult(officer);

            int hp = 50;
            try { hp = officer.getHappinessPercent(); } catch { }
            if (hp < 30) mult += 0.15f;
            else if (hp > 70) mult -= 0.10f;

            Actor king = null;
            try { king = k.king; } catch { }
            if (king != null && MilitaryOfficerRebellion.SameClan(officer, king)) mult -= 0.15f;

            if (mult < 0.4f) mult = 0.4f;
            if (mult > 1.9f) mult = 1.9f;

            p *= mult;

            if (pMorale < LOW_MORALE) p = Math.Max(p, LOW_MORALE_CHANCE);
            if (p > 0.85f) p = 0.85f;
            return p;
        }

        private static float TraitChanceMult(Actor pOfficer)
        {
            float m = 1f;
            if (HasTrait(pOfficer, "cn_rebel")) m += 0.20f;
            if (HasTrait(pOfficer, "evil")) m += 0.15f;
            if (HasTrait(pOfficer, "bloodlust")) m += 0.12f;
            if (HasTrait(pOfficer, "cn_covetous")) m += 0.15f;
            if (HasTrait(pOfficer, "cn_domineering")) m += 0.12f;
            if (HasTrait(pOfficer, "cn_risk_taking")) m += 0.10f;
            if (HasTrait(pOfficer, "cn_fierce")) m += 0.08f;
            if (HasTrait(pOfficer, "cn_strength_admiring")) m += 0.08f;
            if (HasTrait(pOfficer, "cn_suspicious")) m += 0.08f;

            if (HasTrait(pOfficer, "cn_loyal")) m -= 0.25f;
            if (HasTrait(pOfficer, "cn_orderly")) m -= 0.12f;
            if (HasTrait(pOfficer, "cn_deliberate")) m -= 0.10f;
            if (HasTrait(pOfficer, "cn_merciful")) m -= 0.08f;
            if (HasTrait(pOfficer, "cn_filial")) m -= 0.08f;
            if (HasTrait(pOfficer, "cn_strategist")) m -= 0.08f;

            float war = 10f;
            try { if (pOfficer.stats != null) war = pOfficer.stats["warfare"]; } catch { }
            if (war >= 15f) m += 0.10f;
            else if (war < 8f) m -= 0.10f;

            if (m < 0.5f) m = 0.5f;
            if (m > 1.8f) m = 1.8f;
            return m;
        }

        private static bool IsRadical(Actor pOfficer)
        {
            return HasTrait(pOfficer, "cn_rebel") || HasTrait(pOfficer, "evil") || HasTrait(pOfficer, "bloodlust")
                || HasTrait(pOfficer, "cn_covetous") || HasTrait(pOfficer, "cn_domineering") || HasTrait(pOfficer, "cn_risk_taking");
        }

        // ═══════════ A 请饷 ═══════════

        private static void DoAskPay(Kingdom k, City c, Actor officer, Actor leader, int pMorale, bool pTogether)
        {
            try
            {
                int gold = TotalGold(k);
                bool grant = gold >= 30;
                int moved = 0;

                if (grant)
                {
                    int give = Mathf.Clamp(gold / 10, 10, 30);
                    City cap = null;
                    try { cap = k.capital; } catch { }
                    if (cap == null || cap == c || cap.kingdom != k) cap = null;
                    if (cap != null)
                    {
                        try { moved = CommercialStateSystem.MoveResource(cap, c, "gold", give); } catch { }
                    }
                    if (moved < 10) grant = false;
                }

                try { c.data.set(KeyAsk, Date.getCurrentYear()); } catch { }

                string who = pTogether ? $"太守{leader.name}与都尉{officer.name}联名请饷" : $"都尉{officer.name}请饷";
                string cn = c.name;

                if (grant)
                {
                    int nm = Mathf.Clamp(pMorale + 12, MORALE_MIN, MORALE_MAX);
                    try { c.data.set(KeyMorale, nm); } catch { }
                    try { c.data.set(KeyCool, Date.getCurrentYear() + 1); } catch { }
                    try { c.data.set(KeyRefuse, 0); } catch { }
                    AskSent++; AskGranted++;
                    ExtLog.Info($"Mutiny: [{cn}] {who} → 王国拨金 {moved}（军心 {pMorale} → {nm}）");
                    try { Ext1Chronicle.StrongholdMutiny(k, c, $"{cn} {who}，得金{CnNum(moved)}，军心稍安。", "law"); } catch { }
                }
                else
                {
                    int nm = Mathf.Clamp(pMorale - 10, MORALE_MIN, MORALE_MAX);
                    try { c.data.set(KeyMorale, nm); } catch { }
                    try { c.data.set(KeyCool, Date.getCurrentYear() + 1); } catch { }
                    int refuse = 0;
                    try { c.data.get(KeyRefuse, out refuse, 0); } catch { }
                    try { c.data.set(KeyRefuse, refuse + 1); } catch { }
                    AskSent++; AskRefused++;
                    ExtLog.Info($"Mutiny: [{cn}] {who} → 王国拒（国富 {gold}）→ 军心 {pMorale} → {nm}");
                    try { Ext1Chronicle.StrongholdMutiny(k, c, $"{cn} {who}，不获，军心愈离。", "law"); } catch { }
                }
            }
            catch (Exception e) { ExtLog.Debug("Mutiny.DoAskPay: " + e.Message); }
        }

        // ═══════════ C 兵变 / 同谋 割据 ═══════════

        private static void DoSeize(Kingdom k, City c, Actor officer, Actor leader, int pMorale, bool pTogether)
        {
            try
            {
                string oldName = c.name;
                string oldKName = k.name;

                Actor founder = officer;
                if (pTogether)
                {
                    founder = leader;   // 同谋：太守为君，都尉掌兵
                }
                else
                {
                    // 都尉杀太守（复用现有 getHit 伤害通道）
                    try { MilitaryOfficerRebellion.DamageActor(leader, 9999f, officer); } catch { }
                }

                // 割据建国：City.makeOwnKingdom(actor, pRebellion:true, pFellApart:false)
                //   据点由 StrongholdSystem.MakeOwnKingdomPrefix 自动转普通农耕城 + 去「据点」后缀，
                //   新国因此有普通城（不会成无地之国）。
                Kingdom nk = null;
                long cid = 0L;
                try { cid = c.getID(); } catch { }
                try { StrongholdSystem.MutinySeizingCity = cid; } catch { }
                try { nk = c.makeOwnKingdom(founder, true, false); }
                catch (Exception e) { ExtLog.Warn($"Mutiny: makeOwnKingdom 异常 [{e.GetType().Name}] {e.Message}"); }
                try { if (StrongholdSystem.MutinySeizingCity == cid) StrongholdSystem.MutinySeizingCity = 0L; } catch { }

                if (nk == null || !nk.isAlive())
                {
                    // 建国失败（守军不足 / 城已非据点 / 被其它流程改归属）：退化为一次 请饷 式警告
                    int nm = Mathf.Clamp(pMorale + 6, MORALE_MIN, MORALE_MAX);
                    try { c.data.set(KeyMorale, nm); } catch { }
                    try { c.data.set(KeyCool, Date.getCurrentYear() + COOLDOWN_YEARS); } catch { }
                    ExtLog.Warn($"Mutiny: [{oldName}] 哗变 试图 割据 但 makeOwnKingdom 返回空（军心 {pMorale}）→ 暂缓");
                    return;
                }

                string newKName = nk.name;
                string txt;
                if (pTogether)
                {
                    txt = $"{oldName} 军心崩，太守{leader.name}与都尉{officer.name}同谋，据城自立。";
                    Conspired++;
                }
                else
                {
                    txt = $"{oldName} 军心崩，都尉{officer.name}杀太守{leader.name}，据城自立。";
                    Seized++;
                }

                ExtLog.Info($"Mutiny: [{oldName}] 哗变（军心 {pMorale}，都尉 {officer.name}{TraitBrief(officer)}）→ " +
                            $"{(pTogether ? "太守与都尉同谋" : "都尉杀太守")} → 割据建国 [{newKName}]（原 [{oldKName}]）");

                try { Ext1Chronicle.StrongholdMutiny(k, c, txt, "revolt"); } catch { }
                try { Ext1Chronicle.Log(nk, "territory", $"据{oldName}自立。"); } catch { }
                try { OpinionSystem.AddDelta(nk, k, -35, "据点哗变"); } catch { }
                try { c.data.set(KeyCool, 0); } catch { }
            }
            catch (Exception e) { ExtLog.Debug("Mutiny.DoSeize: " + e.Message); }
        }

        // ═══════════ D 投敌 / 献城 ═══════════

        private static bool DoDefect(Kingdom k, City c, Actor officer, Actor leader, int pMorale)
        {
            try
            {
                Kingdom enemy = FindEnemy(k, c);
                if (enemy == null) return false;

                string oldName = c.name;
                string oldKName = k.name;

                // 献城：杀太守（非 同谋 前提），城归敌国，驻军/居民随城归敌，都尉为敌国太守
                try { MilitaryOfficerRebellion.DamageActor(leader, 9999f, officer); } catch { }

                bool ok = false;
                try
                {
                    c.setKingdom(enemy, false);
                    ok = c.kingdom == enemy;
                }
                catch (Exception e) { ExtLog.Debug("Mutiny.DoDefect.setKingdom: " + e.Message); }

                if (!ok) return false;

                // 城内单位改属敌国（驻军随城降；都尉亦归敌国）
                var units = new List<Actor>();
                try { foreach (Actor a in c.getUnits()) if (a != null) units.Add(a); } catch { }
                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    try
                    {
                        if (a == null || a.data == null) continue;
                        if (a.asset != null && a.asset.is_boat) continue;
                        if (!a.isAlive()) continue;
                        if (a.kingdom == enemy) continue;
                        a.setKingdom(enemy);
                    }
                    catch { }
                }

                // 都尉 领 太守（敌国）
                try { if (c.leader != officer) c.setLeader(officer, true); } catch (Exception e) { ExtLog.Debug("Mutiny.DoDefect.setLeader: " + e.Message); }

                Defected++;
                try { c.data.set(KeyCool, 0); } catch { }
                try { c.data.set(KeyOwner, enemy.getID()); } catch { }
                try { c.data.set(KeyLastYear, 0); } catch { }

                ExtLog.Info($"Mutiny: [{oldName}] 都尉 {officer.name}{TraitBrief(officer)} 献城于 [{enemy.name}]（军心 {pMorale}）→ 原 [{oldKName}] 失据点");
                try { Ext1Chronicle.StrongholdMutiny(k, c, $"{oldName} 都尉{officer.name}以城献于{enemy.name}。", "revolt"); } catch { }
                try { Ext1Chronicle.Log(enemy, "territory", $"得{oldName}（自{oldKName}来降）。"); } catch { }
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("Mutiny.DoDefect: " + e.Message);
                return false;
            }
        }

        /// <summary>找 k 的当前敌国（活跃战争里的对侧存活国；取离据点最近者）。</summary>
        private static Kingdom FindEnemy(Kingdom k, City c)
        {
            try
            {
                if (World.world == null || World.world.wars == null) return null;
                List<War> raw = World.world.wars.list;
                if (raw == null) return null;

                Vector2 from = c.city_center;
                Kingdom best = null;
                float bd = float.MaxValue;

                for (int i = 0; i < raw.Count; i++)
                {
                    War w = raw[i];
                    if (w == null) continue;
                    try { if (w.hasEnded()) continue; } catch { continue; }

                    bool hasK = false;
                    try { hasK = w.hasKingdom(k); } catch { }
                    if (!hasK) continue;

                    bool kAtt = false;
                    try { kAtt = w.isAttacker(k); } catch { }
                    IEnumerable<Kingdom> other = null;
                    try { other = kAtt ? w.getDefenders() : w.getAttackers(); } catch { }
                    if (other == null) continue;

                    foreach (Kingdom o in other)
                    {
                        if (o == null || ReferenceEquals(o, k)) continue;
                        try { if (o.isRekt() || !o.isAlive()) continue; } catch { }
                        // 取最近（以对方首都与据点距离估算）
                        float d = 999f;
                        try
                        {
                            City oc = o.capital;
                            if (oc != null) d = Vector2.Distance(from, oc.city_center);
                        }
                        catch { }
                        if (d < bd) { bd = d; best = o; }
                    }
                }
                return best;
            }
            catch { return null; }
        }

        // ═══════════ E 兵溃 / 逃散 ═══════════

        private static bool DoDesert(Kingdom k, City c, Actor officer, Actor leader, int pMorale)
        {
            try
            {
                int war = 0;
                try { war = c.countWarriors(); } catch { }
                int want = Math.Max(1, war / 3);

                City dest = NearestOtherCity(k, c);
                if (dest == null)
                {
                    // 无处可去 → 兵变割据（而非 空 逃）
                    DoSeize(k, c, officer, leader, pMorale, MilitaryOfficerRebellion.IsConfidant(officer, leader));
                    return true;
                }

                var cands = new List<Actor>();
                try
                {
                    foreach (Actor a in c.getUnits())
                    {
                        if (a == null || !a.isAlive()) continue;
                        try { if (a.asset != null && a.asset.is_boat) continue; } catch { }
                        if (!a.isWarrior()) continue;
                        if (ReferenceEquals(a, officer) || ReferenceEquals(a, leader)) continue;
                        cands.Add(a);
                        if (cands.Count >= want) break;
                    }
                }
                catch { }

                int moved = 0;
                for (int i = 0; i < cands.Count; i++)
                {
                    try { cands[i].joinCity(dest); moved++; } catch { }
                }

                if (moved == 0) return false;

                int nm = Mathf.Clamp(pMorale + 4, MORALE_MIN, MORALE_MAX);
                try { c.data.set(KeyMorale, nm); } catch { }
                try { c.data.set(KeyCool, Date.getCurrentYear() + 1); } catch { }

                Deserted += moved;
                ExtLog.Info($"Mutiny: [{c.name}] 军心 {pMorale}（急）→ 驻军逃散 {moved} 人（迁至 [{dest.name}]），军心 {pMorale} → {nm}");
                try { Ext1Chronicle.StrongholdMutiny(k, c, $"{c.name} 军心崩，驻军逃散{CnNum(moved)}人。", "revolt"); } catch { }
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("Mutiny.DoDesert: " + e.Message);
                return false;
            }
        }

        // ═══════════ 工具 ═══════════

        private static Actor GetOfficer(City pCity)
        {
            try
            {
                Army army = pCity.army;
                if (army == null || army.data == null) return null;
                Actor cap = army.getCaptain();
                if (cap == null || cap.data == null || !cap.isAlive()) return null;
                return cap;
            }
            catch { return null; }
        }

        private static bool HasTrait(Actor pActor, string pTrait)
        {
            try
            {
                if (pActor == null || pActor.data == null) return false;
                return pActor.hasTrait(pTrait);
            }
            catch { return false; }
        }

        private static int TotalGold(Kingdom pKingdom)
        {
            int s = 0;
            try
            {
                List<City> cs = pKingdom.cities;
                if (cs == null) return 0;
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive() || c.kingdom != pKingdom) continue; } catch { continue; }
                    try { s += c.getResourcesAmount("gold"); } catch { }
                }
            }
            catch { }
            return s;
        }

        private static City NearestOtherCity(Kingdom pKingdom, City pFrom)
        {
            try
            {
                List<City> cs = pKingdom.cities;
                if (cs == null) return null;
                Vector2 from = pFrom.city_center;
                City best = null;
                float bd = float.MaxValue;
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c == pFrom || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive() || c.kingdom != pKingdom) continue; } catch { continue; }
                    if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue;
                    float d = Vector2.Distance(from, c.city_center);
                    if (d < bd) { bd = d; best = c; }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>都尉性格中文简报（最多 3 个）：如「（贪婪/残暴）」。无则空串。</summary>
        public static string TraitBrief(Actor pOfficer)
        {
            try
            {
                var names = new List<string>();
                string[,] map = new string[,] {
                    { "cn_rebel", "叛逆" }, { "evil", "残暴" }, { "bloodlust", "嗜血" },
                    { "cn_covetous", "贪婪" }, { "cn_domineering", "专横" }, { "cn_risk_taking", "冒险" },
                    { "cn_fierce", "凶悍" }, { "cn_strength_admiring", "尚武" }, { "cn_suspicious", "多疑" },
                    { "cn_loyal", "忠贞" }, { "cn_orderly", "守序" }, { "cn_deliberate", "持重" },
                    { "cn_merciful", "仁慈" }, { "cn_filial", "孝" }, { "cn_strategist", "善谋" }
                };
                for (int i = 0; i < map.GetLength(0) && names.Count < 3; i++)
                {
                    if (HasTrait(pOfficer, map[i, 0])) names.Add(map[i, 1]);
                }
                if (names.Count == 0) return "";
                return "（" + string.Join("/", names.ToArray()) + "）";
            }
            catch { return ""; }
        }

        private static string CnNum(int v)
        {
            if (v <= 0) return "零";
            string[] d = { "零", "一", "二", "三", "四", "五", "六", "七", "八", "九" };
            if (v < 10) return d[v];
            if (v < 20) return "十" + (v % 10 == 0 ? "" : d[v % 10]);
            if (v < 100) return d[v / 10] + "十" + (v % 10 == 0 ? "" : d[v % 10]);
            return v.ToString();
        }
    }
}
