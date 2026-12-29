using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 需求11：都尉（武将）叛乱。
    ///
    /// ═══ 规则（用户指定）═══
    ///
    /// 前提：该城有都尉（军队队长），且归化度低于所在档位的分界线：
    ///   直属、藩属：低于分界线 10
    ///   羁縻：     低于分界线 100
    ///
    /// 满足前提后，每年（即位 / 换太守时）按 X% 概率尝试叛乱：
    ///   X = 国家阶段系数：第一个阶段 10%，此后每个阶段 +10%
    ///
    /// ═══ 两条分支 ═══
    ///
    /// ① 都尉与太守是挚友 → 教唆反叛
    ///      成功概率 = 当前反叛概率 + X%
    ///      成功 → 该城直接叛乱
    ///
    /// ② 不是挚友 → 武将叛乱
    ///      流程：都尉尝试杀死太守
    ///            · 期间本城居民会尝试杀死都尉
    ///            · 太守死亡 → 该城叛乱，都尉成为国王，居民停止攻击都尉
    ///            · 都尉死亡 → 无事发生
    ///
    /// ═══ 实现要点 ═══
    ///
    /// 「居民尝试杀死都尉」用原版的攻击目标机制：给居民设 has_attack_target。
    /// 但那样会影响 AI，风险较高。这里改用「直接伤害」的方式，
    /// 更可控也更容易观察。
    /// ═══
    /// </summary>
    internal static class MilitaryOfficerRebellion
    {
        // ═══════════ 参数 ═══════════

        /// <summary>直属/藩属：归化度需低于分界线多少。</summary>
        public const int GAP_DIRECT_VASSAL = 10;
        /// <summary>羁縻：归化度需低于分界线多少。</summary>
        public const int GAP_JIMI = 100;

        /// <summary>国家阶段系数基数（第一个阶段 10%）。</summary>
        public const float PHASE_BASE = 10f;
        /// <summary>每个阶段递增。</summary>
        public const float PHASE_STEP = 10f;

        /// <summary>挚友教唆时额外加的百分点。</summary>
        public const float FRIEND_BONUS = 10f;

        /// <summary>决斗每轮伤害占最大生命的比例。</summary>
        public const float DUEL_DAMAGE_RATIO = 0.08f;
        /// <summary>决斗每轮间隔（秒）。</summary>
        public const float DUEL_TICK = 0.5f;
        /// <summary>决斗最长持续（秒），超时判定失败。</summary>
        public const float DUEL_TIMEOUT = 30f;

        // ═══════════ 状态 ═══════════

        private sealed class Duel
        {
            public long officerId;
            public long leaderId;
            public long cityId;
            public float startedAt;
            public float nextTick;
        }

        /// <summary>进行中的决斗：cityId → 状态。</summary>
        private static readonly Dictionary<long, Duel> _duels = new Dictionary<long, Duel>();

        /// <summary>尝试间隔控制：cityId → 上次尝试年份。</summary>
        private static readonly Dictionary<long, int> _lastTry = new Dictionary<long, int>();

        public static bool Enabled = true;

        // 诊断
        public static int Checks, Conspired, Succeeded, DuelStarted, DuelWon, DuelLost;

        private static bool _patched;

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;
            _patched = true;
            ExtLog.Info("OfficerRebellion: 已启用（都尉叛乱）");
        }

        // ═══════════ 判定入口 ═══════════

        /// <summary>每年 / 即位 / 换太守时调用。</summary>
        public static void CheckCity(City pCity, string pReason)
        {
            if (!Enabled || pCity == null || pCity.data == null) return;

            try
            {
                // 首都永不叛乱
                bool capital = false;
                try { capital = pCity.isCapitalCity(); } catch { }
                if (capital) return;

                // 2026-12-15：据点走「哗变」(StrongholdMutiny)，不走普通城的归化度/决斗这一套
                if (ZongFaZhiExt.States.StateKindSystem.GetCityKind(pCity) == ZongFaZhiExt.States.StateKind.Stronghold) return;

                // 已有决斗在进行 → 只推进，不再判定
                if (_duels.ContainsKey(pCity.getID())) { AdvanceDuel(pCity); return; }

                Kingdom kingdom = pCity.kingdom;
                if (kingdom == null || kingdom.data == null) return;

                // 取都尉（军队队长）
                Actor officer = GetOfficer(pCity);
                if (officer == null || officer.data == null) return;

                // 取太守
                Actor leader = null;
                try { leader = pCity.leader; } catch { }
                if (leader == null || leader.data == null) return;

                // 都尉与太守是同一人 → 跳过
                if (ReferenceEquals(officer, leader)) return;

                Checks++;

                // ── 门槛判定：归化度低于分界线足够多 ──
                CityTier tier = CityNaturalization.GetTier(pCity);
                int nat = CityNaturalization.GetNaturalization(pCity);

                int gap = tier == CityTier.Jimi ? GAP_JIMI : GAP_DIRECT_VASSAL;
                int boundary = TierBoundary(tier);

            // 2026-12-29：实欠旧账放宽都尉起事的归化门槛，最多12点；无债国完全不变。
            int arrearsGate = ZongFaZhiExt.Economy.FiscalArrearsLedger.OfficerGateRelief(kingdom);
            if (nat > boundary - gap + arrearsGate)
                {
                    if (ExtLog.Verbose)
                        ExtLog.Debug($"OfficerRebellion: {pCity.name} 归化度 {nat} 未低于 {boundary - gap}，都尉不反");
                    return;
                }

                // ── 每年只尝试一次 ──
                int year = Date.getCurrentYear();
                int last;
                if (_lastTry.TryGetValue(pCity.getID(), out last) && last == year && pReason == "年度")
                    return;
                _lastTry[pCity.getID()] = year;

                // ── 概率判定 ──
            float x = PhaseBonus(kingdom);
            int arrearsBonus = ZongFaZhiExt.Economy.FiscalArrearsLedger.OfficerChanceBonusPercent(kingdom);
            if (arrearsBonus > 0) x = Math.Min(98f, x + arrearsBonus);
            float roll = UnityEngine.Random.Range(0f, 100f);

                if (roll >= x)
                {
                    if (ExtLog.Verbose)
                        ExtLog.Debug($"OfficerRebellion: {pCity.name} 都尉 {officer.getName()} " +
                                     $"尝试概率 {x:F0}% → 未触发（roll {roll:F1}）");
                    return;
                }

            if (arrearsBonus > 0) ZongFaZhiExt.Economy.FiscalArrearsLedger.OfficerCoupTriggersWithArrears++;
            ExtLog.Info($"OfficerRebellion: {pCity.name} 都尉 {officer.getName()} " +
                $"归化度 {nat}（门槛 {boundary - gap}，欠账放宽{arrearsGate}）→ 触发（{x:F0}%{ (arrearsBonus > 0 ? "，含欠饷+" + arrearsBonus + "%" : "") }）");

                // ── 分支：同谋（夫妻 / 挚友 / 同氏族）→ 教唆；否则 决斗 ──
                bool isFriend = IsConfidant(officer, leader);

                if (isFriend)
                {
                    Conspire(pCity, officer, leader, x, pReason);
                }
                else
                {
                    StartDuel(pCity, officer, leader);
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("OfficerRebellion.CheckCity: " + e.Message);
            }
        }

        // ═══════════ 分支①：教唆反叛 ═══════════

        /// <summary>
        /// 挚友关系 → 教唆反叛。
        /// 成功率 = 当前反叛概率 + X%。
        /// </summary>
        private static void Conspire(City pCity, Actor pOfficer, Actor pLeader, float pX, string pReason)
        {
            try
            {
                CityTier tier = CityNaturalization.GetTier(pCity);
                int loyalty = SafeLoyalty(pCity);
                float baseP = CityRebellionSystem.RebellionChance(loyalty, tier) * 100f;

                float successP = Mathf.Clamp(baseP + pX, 0f, 100f);
                float roll = UnityEngine.Random.Range(0f, 100f);

                Conspired++;

                if (roll < successP)
                {
                    Succeeded++;
                    ExtLog.Info($"OfficerRebellion: {pCity.name} 教唆成功！" +
                                $"（基础 {baseP:F0}% + X {pX:F0}% = {successP:F0}%，roll {roll:F1}）→ 该城叛乱");

                    try
                    {
                        ZongFaZhiExt.Chronicle.Ext1Chronicle.OfficerConspire(
                            pCity.kingdom, pCity, pOfficer.getName(), pLeader.getName(),
                            ConfidantLabel(pOfficer, pLeader));
                    }
                    catch { }
                    TriggerRebellion(pCity);
                }
                else
                {
                    ExtLog.Info($"OfficerRebellion: {pCity.name} 教唆失败" +
                                $"（{successP:F0}%，roll {roll:F1}）");
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("OfficerRebellion.Conspire: " + e.Message);
            }
        }

        // ═══════════ 分支②：武将叛乱（决斗）═══════════

        private static void StartDuel(City pCity, Actor pOfficer, Actor pLeader)
        {
            try
            {
                _duels[pCity.getID()] = new Duel
                {
                    officerId = pOfficer.getID(),
                    leaderId = pLeader.getID(),
                    cityId = pCity.getID(),
                    startedAt = Time.realtimeSinceStartup,
                    nextTick = Time.realtimeSinceStartup + DUEL_TICK
                };

                DuelStarted++;

                ExtLog.Info($"OfficerRebellion: {pCity.name} 都尉 {pOfficer.getName()} " +
                            $"发动叛乱，试图杀死太守 {pLeader.getName()}");

                try
                {
                    ZongFaZhiExt.Chronicle.Ext1Chronicle.OfficerRevolt(
                        pCity.kingdom, pCity, pOfficer.getName(), pLeader.getName());
                }
                catch { }
            }
            catch (Exception e)
            {
                ExtLog.Debug("OfficerRebellion.StartDuel: " + e.Message);
            }
        }

        /// <summary>
        /// 推进一场决斗。每 DUEL_TICK 秒互相造成一次伤害。
        ///
        /// 由年度判定 / 每帧 tick 调用。
        /// </summary>
        private static void AdvanceDuel(City pCity)
        {
            try
            {
                Duel d;
                if (!_duels.TryGetValue(pCity.getID(), out d)) return;

                float now = Time.realtimeSinceStartup;

                // 超时
                if (now - d.startedAt > DUEL_TIMEOUT)
                {
                    _duels.Remove(pCity.getID());
                    DuelLost++;
                    ExtLog.Info($"OfficerRebellion: {pCity.name} 决斗超时，叛乱失败");
                    return;
                }

                if (now < d.nextTick) return;
                d.nextTick = now + DUEL_TICK;

                Actor officer = FindActor(d.officerId);
                Actor leader = FindActor(d.leaderId);

                // 一方已死
                if (officer == null || !officer.isAlive())
                {
                    _duels.Remove(pCity.getID());
                    DuelLost++;
                    ExtLog.Info($"OfficerRebellion: {pCity.name} 都尉已死，无事发生");

                    try
                    {
                        ZongFaZhiExt.Chronicle.Ext1Chronicle.OfficerSlain(
                            pCity.kingdom, pCity, officer.getName());
                    }
                    catch { }
                    return;
                }

                if (leader == null || !leader.isAlive())
                {
                    _duels.Remove(pCity.getID());
                    DuelWon++;
                    ExtLog.Info($"OfficerRebellion: {pCity.name} 太守已死 → 都尉夺城");

                    try
                    {
                        ZongFaZhiExt.Chronicle.Ext1Chronicle.OfficerKillLeader(
                            pCity.kingdom, pCity, officer.getName(), leader.getName());
                    }
                    catch { }
                    TriggerRebellion(pCity);
                    return;
                }

                // 互相伤害
                DamageActor(leader, OfficerAttackPower(officer), officer);
                DamageActor(officer, ResidentAttackPower(pCity, officer), leader);
            }
            catch (Exception e)
            {
                ExtLog.Debug("OfficerRebellion.AdvanceDuel: " + e.Message);
            }
        }

        /// <summary>都尉的攻击力：按武力与目标生命估算。</summary>
        private static float OfficerAttackPower(Actor pOfficer)
        {
            try
            {
                float war = pOfficer.stats != null ? pOfficer.stats["warfare"] : 10f;
                return Mathf.Max(1f, war * DUEL_DAMAGE_RATIO);
            }
            catch { return 2f; }
        }

        /// <summary>居民的攻击力：随城中居民数量增长（人多势众）。</summary>
        private static float ResidentAttackPower(City pCity, Actor pOfficer)
        {
            try
            {
                int pop = pCity.getPopulationPeople();
                // 每 50 人相当于 1 点伤害，封顶 20
                float power = Mathf.Clamp(pop / 50f, 0f, 20f);
                return Mathf.Max(0.5f, power * DUEL_DAMAGE_RATIO * 10f);
            }
            catch { return 1f; }
        }

        /// <summary>
        /// 对 Actor 造成伤害。
        ///
        /// 用原版的 getHit(float, bool, AttackType, BaseSimObject, bool, bool, bool)：
        ///   pDamage         伤害值
        ///   pFlash          是否闪红（true 让玩家看到交战）
        ///   pAttackType     Other
        ///   pAttacker       攻击者（给经验/仇恨用，可为 null）
        ///   pSkipIfShake    受击硬直期间跳过
        ///   pMetallicWeapon 金属武器（影响音效与护甲）
        ///   pCheckDamageReduction 是否计算护甲减免
        /// </summary>
        public static void DamageActor(Actor pActor, float pDamage, Actor pAttacker = null)
        {
            try
            {
                if (pActor == null || pActor.data == null) return;
                if (pDamage <= 0f) return;

                MethodInfo m = _miGetHit;
                if (m == null)
                {
                    m = typeof(Actor).GetMethod("getHit",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _miGetHit = m;
                }
                if (m == null) return;

                object attackType = Enum.ToObject(
                    m.GetParameters()[2].ParameterType, 5);   // AttackType.Other

                m.Invoke(pActor, new object[] {
                    pDamage, true, attackType, pAttacker, false, false, true
                });
            }
            catch (Exception e)
            {
                ExtLog.Debug("OfficerRebellion.DamageActor: " + e.Message);
            }
        }

        private static MethodInfo _miGetHit;

        // ═══════════ 触发叛乱 ═══════════

        private static void TriggerRebellion(City pCity)
        {
            try
            {
                // 复用 CityRebellionSystem 的叛乱流程
                CityRebellionSystem.ForceRebel(pCity);
            }
            catch (Exception e)
            {
                ExtLog.Warn("OfficerRebellion.TriggerRebellion: " + e.Message);
            }
        }

        // ═══════════ 工具 ═══════════

        /// <summary>取城里的都尉（军队队长）。</summary>
        private static Actor GetOfficer(City pCity)
        {
            try
            {
                Army army = pCity.army;
                if (army == null || army.data == null) return null;

                Actor c = army.getCaptain();
                if (c == null || c.data == null || !c.isAlive()) return null;
                return c;
            }
            catch { return null; }
        }

        /// <summary>
        /// 同谋关系（2026-12-15 扩展）：夫妻（lover） / 挚友（best friend） / 同氏族（clan）。
        /// 都尉与太守为同谋时：普通城走「教唆」而非决斗；据点哗变走「同谋」而非杀太守。
        /// </summary>
        public static bool IsConfidant(Actor pA, Actor pB)
        {
            try
            {
                if (pA == null || pB == null || ReferenceEquals(pA, pB)) return false;
                if (IsBestFriend(pA, pB)) return true;
                if (IsLover(pA, pB)) return true;
                if (SameClan(pA, pB)) return true;
            }
            catch { }
            return false;
        }

        /// <summary>夫妻（游戏里配偶存于 Actor.lover）。</summary>
        public static bool IsLover(Actor pA, Actor pB)
        {
            try
            {
                if (pA == null || pB == null || ReferenceEquals(pA, pB)) return false;
                if (pA.hasLover())
                {
                    Actor lo = pA.lover;
                    if (lo != null && ReferenceEquals(lo, pB)) return true;
                }
                if (pB.hasLover())
                {
                    Actor ll = pB.lover;
                    if (ll != null && ReferenceEquals(ll, pA)) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>同氏族。</summary>
        public static bool SameClan(Actor pA, Actor pB)
        {
            try
            {
                if (pA == null || pB == null || ReferenceEquals(pA, pB)) return false;
                if (!pA.hasClan() || !pB.hasClan()) return false;
                Clan c1 = pA.clan;
                Clan c2 = pB.clan;
                return c1 != null && c2 != null && ReferenceEquals(c1, c2);
            }
            catch { return false; }
        }

        /// <summary>同谋关系的中文词（用于史官文案）：「为夫妻」「为挚友」「为同族」；无则「善」。</summary>
        public static string ConfidantLabel(Actor pA, Actor pB)
        {
            try
            {
                if (IsLover(pA, pB)) return "为夫妻";
                if (IsBestFriend(pA, pB)) return "为挚友";
                if (SameClan(pA, pB)) return "为同族";
            }
            catch { }
            return "善";
        }

        private static bool IsBestFriend(Actor pA, Actor pB)
        {
            try
            {
                if (pA == null || pB == null) return false;
                if (!pA.hasBestFriend()) return false;

                Actor bf = pA.getBestFriend();
                return bf != null && ReferenceEquals(bf, pB);
            }
            catch { return false; }
        }

        /// <summary>各档位的「分界线」（归化度阈值）。</summary>
        private static int TierBoundary(CityTier pTier)
        {
            switch (pTier)
            {
                case CityTier.Direct: return CityNaturalization.TIER_DIRECT;   // 60
                case CityTier.Jimi: return CityNaturalization.TIER_JIMI;       // 10
                default: return CityNaturalization.TIER_JIMI;                  // 藩属下限 10
            }
        }

        /// <summary>
        /// 国家阶段系数 X（用户指定，按阶段查表）。
        ///
        ///   绥靖(1) 40%   盛世(2) 10%   巩固(3) 20%   衰落(4) 75%
        ///   中兴(5) 30%   危机(6) 90%   承继(7) 40%
        ///
        /// 注：绥靖期高、盛世低，符合「新朝初立人心未定，盛世最稳」的直觉。
        /// </summary>
        private static float PhaseBonus(Kingdom pKingdom)
        {
            int phase = PhaseOf(pKingdom);

            switch (phase)
            {
                case 1: return 40f;   // Pacification 绥靖
                case 2: return 10f;   // Prosperity   盛世
                case 3: return 20f;   // Consolidation 巩固
                case 4: return 75f;   // Decline      衰落
                case 5: return 30f;   // Revival      中兴
                case 6: return 90f;   // Crisis       危机
                case 7: return 40f;   // Inherited    承继
                default: return 40f;  // Unknown 按承继处理
            }
        }

        /// <summary>读朝代阶段。</summary>
        private static int PhaseOf(Kingdom pKingdom)
        {
            try
            {
                Type t = ZfzBridge.FindType("Chinese_Name.utils.DynastyPhaseCore");
                if (t == null) return 1;

                // 从账本读当前阶段的 state
                Type tLedger = ZfzBridge.FindType("Chinese_Name.debug.LineageLedger");
                if (tLedger == null) return 1;

                MethodInfo miCur = tLedger.GetMethod("TryGetCountry",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (miCur == null) return 1;

                object[] args = { pKingdom.getID(), null };
                if (!(bool)miCur.Invoke(null, args)) return 1;
                object rec = args[1];
                if (rec == null) return 1;

                // rec.Current() 返回 DynastyRecord，其中有 phaseState
                MethodInfo miRecordCur = rec.GetType().GetMethod("Current",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (miRecordCur == null) return 1;

                object dyn = miRecordCur.Invoke(rec, null);
                if (dyn == null) return 1;

                FieldInfo fiPhase = dyn.GetType().GetField("phaseState",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object state = fiPhase?.GetValue(dyn);
                if (state == null) return 1;

                FieldInfo fiPhase2 = state.GetType().GetField("phase",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fiPhase2 == null) return 1;

                return Convert.ToInt32(fiPhase2.GetValue(state));
            }
            catch { return 1; }
        }

        private static int SafeLoyalty(City pCity)
        {
            try { return pCity.getLoyalty(true); } catch { return 0; }
        }

        private static Actor FindActor(long pId)
        {
            try
            {
                if (World.world == null || World.world.units == null) return null;
                return World.world.units.get(pId);
            }
            catch { return null; }
        }

        // ═══════════ 每帧推进 ═══════════

        /// <summary>由主循环每帧调用，推进进行中的决斗。</summary>
        public static void Tick()
        {
            if (_duels.Count == 0) return;

            var done = new List<long>();

            // 2026-12-15 修：AdvanceDuel / TriggerRebellion 内部会改 _duels（Remove/新增决斗）→
            //   直接 foreach _duels 会抛「Collection was modified」中断整轮决斗推进。
            //   改为遍历快照。
            var snapshot = new List<KeyValuePair<long, Duel>>(_duels);
            foreach (var kv in snapshot)
            {
                City city = null;
                try { city = World.world.cities.get(kv.Key); } catch { }

                if (city == null || city.data == null) { done.Add(kv.Key); continue; }

                AdvanceDuel(city);
            }

            foreach (long id in done) _duels.Remove(id);
        }

        public static void Reset()
        {
            _duels.Clear();
            _lastTry.Clear();
            Checks = Conspired = Succeeded = 0;
            DuelStarted = DuelWon = DuelLost = 0;
        }

        /// <summary>进行中的决斗数量（调试用）。</summary>
        public static int ActiveDuels { get { return _duels.Count; } }
    }
}
