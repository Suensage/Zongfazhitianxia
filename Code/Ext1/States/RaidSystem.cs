using System;
using System.Collections.Generic;
using UnityEngine;
using Chinese_Name.debug;
using Chinese_Name.lineage;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 需求17：劫掠系统（v3，真打 + 按双方损失计战果）。
    ///
    /// ═══ 用户定稿（2026-12-14）═══
    ///
    ///   ① 游牧国家的太守（City.leader，非国王）发动，不宣战
    ///   ② 5 因素：两国关系 / 发起城无家可归人口比例 / 发起城食物·人口比 /
    ///      发起城军队数 / 目标城军队数；目标农耕国概率更高
    ///   ③ 一次劫掠 ≤ 半年（= 6 个月 = 30 世界秒；1 个月 = 5 秒）
    ///   ④ 真打：劫掠队真的传送到目标城，临时敌对，双方实际厮杀
    ///   ⑤ 战果 = 被掠方损失分 − 劫掠方损失分：
    ///        劫掠方：每战损 1 人 +1；太守/都尉死亡 +5
    ///        被掠方：每死军人 +1；平民 +0.5；损毁房屋 +1；太守/都尉死亡 +5
    ///   ⑥ 掠夺：无家可归者 / 牲畜 / 财富(gold) / 食物，按战果取一部分
    ///   ⑦ 被掠城忠诚 −10；被掠国 25% 概率宣战
    ///
    /// ═══ 真实战斗怎么实现 ═══
    ///
    ///   原版文明国之间不互相攻击（`Kingdom.isEnemy` 为 false → canAttackTarget 拦下）。
    ///   劫掠期间：
    ///     · RaidPatch 前缀 `Kingdom.isEnemy` → 对「劫掠对」返回 true（绕开缓存）
    ///     · RaidPatch 后置 `BaseSimObject.canAttackTarget` → 允许劫掠队打被掠方平民
    ///   劫掠队（太守 + 60% 战士）被直接传送到目标城；双方 `b3_findEnemyTarget`
    ///   会按 isEnemy 自动索敌开打 → 真实死亡、真实房屋损毁。
    ///
    ///   战损统计：
    ///     · RaidPatch 前缀 `Actor.die` → NoteDeath
    ///     · RaidPatch 前缀 `Building.startDestroyBuilding` → NoteHouseDestroyed
    ///
    /// ═══ 存储 ═══
    ///
    ///   劫掠只在内存（≤ 半年，短命）；读档/换世界即清空。
    ///   冷却：发起城 data.ext1_raid_year；被掠：目标城 data.ext1_raid_sacked_year。
    ///   队员标记：actor data.ext1_raid_id。
    /// ═══
    /// </summary>
    internal static class RaidSystem
    {
        public static bool Enabled = true;

        // ── 数据键 ──
        public const string KeyRaidId = "ext1_raid_id";
        public const string KeyLastRaidYear = "ext1_raid_year";
        public const string KeySackedYear = "ext1_raid_sacked_year";

        // ── 时间 ──
        /// <summary>一年 = 12 月 = 60 世界秒；一个月 = 5 秒。</summary>
        public const double SECONDS_PER_MONTH = 5.0;
        /// <summary>一次劫掠上限：半年 = 6 个月 = 30 秒。</summary>
        public const double RAID_MAX_MONTHS = 6.0;

        // ── 触发 ──
        /// <summary>同城劫掠冷却：2 年（用户 2026-12-15 定回 2 年；自动判定与笔刷都遵守）。</summary>
        public const int COOLDOWN_YEARS = 2;
        /// <summary>全国每年最多劫掠次数。</summary>
        public const int MAX_RAIDS_PER_YEAR = 2;
        public const int MIN_WARRIORS = 3;
        public const float TARGET_ARMY_RATIO_MAX = 2.0f;
        /// <summary>目标距离上限（格）——「同大区 + 相邻大区」的近似。</summary>
        public const float MAX_DISTANCE = 70f;

        // ── 5 因素权重 ──
        public const float W_RELATION = 0.40f;
        public const float W_HOMELESS = 0.20f;
        public const float W_FOOD = 0.25f;
        public const float W_ARMY = 0.15f;
        public const float PROB_SCALE = 0.8f;
        public const float MAX_ANNUAL_PROB = 0.85f;
        public const float HOMELESS_FULL_RATIO = 0.30f;
        public const float FOOD_PER_CAPITA_FULL = 3.0f;

        // ── 目标种类修正（农业国更容易被劫掠）──
        public const float TARGET_TYPE_AGRARIAN = 1.25f;
        public const float TARGET_TYPE_NOMADIC = 0.85f;

        // ── 劫掠队 ──
        public const float PARTY_RATIO = 0.60f;

        // ── 战果计分 ──
        public const double SCORE_VICTIM_WARRIOR = 1.0;
        public const double SCORE_VICTIM_CIVILIAN = 0.5;
        public const double SCORE_VICTIM_HOUSE = 1.0;
        public const double SCORE_LEADER = 5.0;
        /// <summary>战果 → 掠夺系数：G = 20 → 满额基础比例。</summary>
        public const double OUTCOME_FULL_SCORE = 20.0;

        // ── 掠夺 ──
        public const float BASE_HOMELESS_RATIO = 0.60f;
        public const float BASE_LIVESTOCK_RATIO = 0.40f;
        public const float BASE_GOLD_RATIO = 0.40f;
        public const float BASE_FOOD_RATIO = 0.25f;
        public const int CAP_HOMELESS = 20;
        public const int CAP_LIVESTOCK = 12;
        public const int CAP_GOLD = 200;
        public const int CAP_FOOD = 150;

        // ── 后果 ──
        public const double WAR_CHANCE = 0.35;   // 2026-12-18：0.25→0.35（被掠国更常不甘受掠而宣战 → 边地更多战事）

        // ── 运行态 ──
        private static readonly Dictionary<long, RaidState> _raids = new Dictionary<long, RaidState>();
        private static long _nextId = 1;
        private static int _lastYear = int.MinValue;
        private static int _worldSeed = int.MinValue;
        private static float _nextTick;

        // ── 统计 ──
        public static int Started, Finished, Sacked, DeclaredWar;

        public static void Reset()
        {
            _raids.Clear();
            _nextId = 1;
            _lastYear = int.MinValue;
            _worldSeed = int.MinValue;
            _nextTick = 0f;
            Started = Finished = Sacked = DeclaredWar = 0;
        }

        public static bool IsActive { get { return _raids.Count > 0; } }

        // ═══════════ 小工具 ═══════════

        private static int CurrentYear()
        {
            try { return Date.getCurrentYear(); } catch { return 0; }
        }

        private static double WorldTime()
        {
            try { return World.world.getCurWorldTime(); } catch { return 0.0; }
        }

        private static City GetCity(long pId)
        {
            try
            {
                if (pId <= 0L || World.world == null || World.world.cities == null) return null;
                City c = World.world.cities.get(pId);
                if (c == null || c.isRekt() || !c.isAlive()) return null;
                return c;
            }
            catch { return null; }
        }

        private static Kingdom GetKingdom(long pId)
        {
            try
            {
                if (pId <= 0L || World.world == null || World.world.kingdoms == null) return null;
                Kingdom k = World.world.kingdoms.get(pId);
                if (k == null || k.isRekt() || !k.isAlive()) return null;
                return k;
            }
            catch { return null; }
        }

        private static bool IsAliveKingdom(Kingdom k)
        {
            if (k == null || k.data == null) return false;
            try { if (k.isRekt() || !k.isAlive()) return false; } catch { return false; }
            return true;
        }

        // ═══════════ 查询（供补丁用） ═══════════

        public static long GetRaidId(Actor pActor)
        {
            if (pActor == null || pActor.data == null) return -1L;
            try
            {
                long v = -1L;
                pActor.data.get(KeyRaidId, out v, -1L);
                return v;
            }
            catch { return -1L; }
        }

        /// <summary>两个王国是否正处于劫掠敌对（不宣战，仅劫掠窗口）。</summary>
        public static bool IsRaidEnemyPair(Kingdom pA, Kingdom pB)
        {
            if (pA == null || pB == null || pA == pB || _raids.Count == 0) return false;
            try
            {
                long a = pA.getID();
                long b = pB.getID();
                foreach (var r in _raids.Values)
                {
                    if (r == null || r.resolved) continue;
                    if ((r.raiderKingdomId == a && r.targetKingdomId == b) ||
                        (r.raiderKingdomId == b && r.targetKingdomId == a)) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>劫掠队成员能否攻击被掠方平民（canAttackTarget 放宽）。</summary>
        public static bool CanRaidAttack(BaseSimObject pAttacker, BaseSimObject pTarget)
        {
            try
            {
                if (pAttacker == null || pTarget == null || pAttacker == pTarget) return false;
                if (!pAttacker.isActor() || !pTarget.isActor()) return false;

                Actor atk = pAttacker.a;
                Actor def = pTarget.a;
                if (atk == null || def == null) return false;

                long raidId = GetRaidId(atk);
                if (raidId <= 0L) return false;

                RaidState r;
                if (!_raids.TryGetValue(raidId, out r) || r == null || r.resolved) return false;

                if (def.city == null || def.city.getID() != r.targetCityId) return false;
                if (def.asset != null && !def.asset.can_be_killed_by_stuff) return false;
                if (def.isInsideSomething()) return false;

                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 劫掠期间的战斗范围规则（canAttackTarget 后置用）：
        ///   +1 允许 / -1 禁止 / 0 无规则（按原版走）
        ///
        /// 规则：**只有「劫掠队 ↔ 目标城的人」互相可打**；
        ///   · 目标国其他城市的军队/居民 → 不参与（禁止）
        ///   · 劫掠国非队员 → 不参与（禁止）
        ///   · 城楼（BuildingTower）等建筑 → 不参与（禁止）
        /// 这样「守军」就真的是目标城自己的守军，不会变成全王国围殴。
        /// </summary>
        public static int RaidAttackRule(BaseSimObject pAttacker, BaseSimObject pTarget)
        {
            if (pAttacker == null || pTarget == null || _raids.Count == 0) return 0;

            try
            {
                Actor atk = pAttacker.isActor() ? pAttacker.a : null;
                Actor tgt = pTarget.isActor() ? pTarget.a : null;
                long partyRaid = atk != null ? GetRaidId(atk) : -1L;

                // ── 劫掠队出手 ──
                if (atk != null && partyRaid > 0L)
                {
                    RaidState r = null;
                    if (!_raids.TryGetValue(partyRaid, out r) || r == null || r.resolved) return 0;

                    if (tgt != null)
                    {
                        if (tgt.city != null && tgt.city.getID() == r.targetCityId) return 1;  // 目标城军民可打
                        return -1;                                                              // 别处的人不打
                    }
                    if (pTarget.isBuilding())
                    {
                        City bc = null;
                        try { bc = pTarget.b != null ? pTarget.b.city : null; } catch { }
                        if (bc != null && bc.getID() == r.targetCityId) return 1;               // 目标城建筑可拆
                        return -1;
                    }
                    return -1;
                }

                // ── 目标城的人出手（守军/平民）──
                if (atk != null && atk.city != null)
                {
                    long atkCity = atk.city.getID();
                    foreach (var rr in _raids.Values)
                    {
                        if (rr == null || rr.resolved || rr.targetCityId != atkCity) continue;

                        if (tgt != null && GetRaidId(tgt) == rr.id)
                        {
                            // 打劫掠队员：目标城的守军**和平民**都可以还手（用户 2026-12-14 定）
                            return 1;
                        }
                        if (tgt != null) return -1;                              // 打劫掠国其他人：不允许
                        return -1;                                               // 打建筑：不允许
                    }
                }

                // ── 城楼/建筑出手 ──
                if (pAttacker.isBuilding())
                {
                    City bc = null;
                    try { bc = pAttacker.b != null ? pAttacker.b.city : null; } catch { }
                    if (bc != null)
                    {
                        long bcId = bc.getID();
                        foreach (var rr in _raids.Values)
                        {
                            if (rr == null || rr.resolved) continue;
                            if (rr.targetCityId == bcId)
                            {
                                // 目标城的城楼：劫掠期间不参战（否则 17 人也会被塔射光）
                                if (tgt != null && GetRaidId(tgt) > 0L) return -1;
                                return -1;
                            }
                        }
                    }
                }
            }
            catch { }

            return 0;
        }

        // ═══════════ 年度评估 ═══════════

        public static void AnnualTick()
        {
            if (!Enabled) return;

            try
            {
                if (World.world == null || World.world.kingdoms == null) return;

                int year = CurrentYear();
                if (year == _lastYear) return;
                _lastYear = year;

                int seed = 0;
                try { seed = MapBox.current_world_seed_id; } catch { }
                if (seed != _worldSeed)
                {
                    _worldSeed = seed;
                    _raids.Clear();
                }

                List<Kingdom> list = World.world.kingdoms.list;
                if (list == null) return;

                // 每个游牧国家每年最多 MAX_RAIDS_PER_YEAR 次
                var yearCount = new Dictionary<long, int>();

                for (int i = 0; i < list.Count; i++)
                {
                    Kingdom k = list[i];
                    if (!IsAliveKingdom(k)) continue;
                    if (!k.isCiv()) continue;
                    try { if (!StateKindSystem.IsNomadic(k)) continue; } catch { continue; }

                    List<City> cities = k.cities;
                    if (cities == null || cities.Count == 0) continue;

                    int cnt;
                    yearCount.TryGetValue(k.getID(), out cnt);

                    for (int ci = 0; ci < cities.Count && cnt < MAX_RAIDS_PER_YEAR; ci++)
                    {
                        City city = cities[ci];
                        if (city == null || city.data == null) continue;
                        try { if (city.isRekt() || !city.isAlive() || city.kingdom != k) continue; } catch { continue; }

                        if (TryStartRaid(k, city, year))
                        {
                            cnt++;
                            yearCount[k.getID()] = cnt;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Raid.AnnualTick: " + e.Message);
            }
        }

        private static bool TryStartRaid(Kingdom pRaiderK, City pRaiderCity, int pYear)
        {
            try
            {
                // 太守（非国王）
                Actor leader = pRaiderCity.leader;
                if (leader == null || leader.data == null) return false;
                if (pRaiderK.king != null && leader == pRaiderK.king) return false;

                // 己方军队数
                int ownWarriors = 0;
                try { ownWarriors = pRaiderCity.countWarriors(); } catch { }
                if (ownWarriors < MIN_WARRIORS) return false;

                // 冷却
                int lastYear = -9999;
                try { pRaiderCity.data.get(KeyLastRaidYear, out lastYear, -9999); } catch { }
                if (pYear - lastYear < COOLDOWN_YEARS) return false;

                // 已经在该城劫掠中？
                foreach (var r in _raids.Values)
                    if (r != null && !r.resolved && r.raiderCityId == pRaiderCity.getID()) return false;

                // 选目标
                Kingdom targetK; City targetCity; float targetScore;
                if (!PickTarget(pRaiderK, pRaiderCity, ownWarriors, out targetK, out targetCity, out targetScore)) return false;

                int targetWarriors = 0;
                try { targetWarriors = targetCity.countWarriors(); } catch { }

                // 5 因素 → 意愿
                RelationState rel = OpinionSystem.GetState(pRaiderK, targetK);
                float R = RelationPressure(rel);
                if (R <= 0f) return false;

                float H = 0f, F = 0f;
                try
                {
                    int pop = pRaiderCity.getPopulationPeople();
                    int homeless = pRaiderCity.countHomeless();
                    if (pop > 0) H = Mathf.Clamp01((homeless / (float)pop) / HOMELESS_FULL_RATIO);

                    int food = pRaiderCity.countFoodTotal();
                    if (pop > 0) F = Mathf.Clamp01(1f - (food / (float)pop) / FOOD_PER_CAPITA_FULL);
                }
                catch { }

                float A = (ownWarriors + targetWarriors) > 0
                    ? ownWarriors / (float)(ownWarriors + targetWarriors)
                    : 0.5f;

                float W = W_RELATION * R + W_HOMELESS * H + W_FOOD * F + W_ARMY * A;

                bool targetNomadic = false;
                try { targetNomadic = StateKindSystem.IsNomadic(targetK); } catch { }
                float T = targetNomadic ? TARGET_TYPE_NOMADIC : TARGET_TYPE_AGRARIAN;

                float p = Mathf.Min(MAX_ANNUAL_PROB, W * PROB_SCALE * T);
                if (p <= 0f) return false;

                double roll = Rng.NextDouble();
                if (roll >= p) return false;

                StartRaid(pRaiderK, pRaiderCity, targetK, targetCity, pYear, ownWarriors, targetWarriors);
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("Raid.TryStartRaid: " + e.Message);
                return false;
            }
        }

        private static float RelationPressure(RelationState pState)
        {
            switch (pState)
            {
                case RelationState.War: return 1.00f;
                case RelationState.Hostile: return 0.85f;
                case RelationState.Tense: return 0.55f;
                case RelationState.Neutral: return 0.20f;
                default: return 0f;   // 友好 / 亲密 / 盟友：不劫掠
            }
        }

        private static bool PickTarget(Kingdom pRaiderK, City pRaiderCity, int pOwnWarriors,
                                       out Kingdom pTargetK, out City pTargetCity, out float pScore)
        {
            pTargetK = null; pTargetCity = null; pScore = float.NegativeInfinity;

            try
            {
                List<Kingdom> list = World.world.kingdoms.list;
                if (list == null) return false;

                Vector2 own = pRaiderCity.city_center;

                for (int i = 0; i < list.Count; i++)
                {
                    Kingdom tk = list[i];
                    if (tk == null || tk == pRaiderK) continue;
                    if (!IsAliveKingdom(tk)) continue;
                    try { if (!tk.isCiv()) continue; if (tk.wild) continue; } catch { continue; }

                    RelationState rel = OpinionSystem.GetState(pRaiderK, tk);
                    if (RelationPressure(rel) <= 0f) continue;

                    List<City> cities = tk.cities;
                    if (cities == null) continue;

                    for (int ci = 0; ci < cities.Count; ci++)
                    {
                        City tc = cities[ci];
                        if (tc == null || tc.data == null) continue;
                        try { if (tc.isRekt() || !tc.isAlive() || tc.kingdom != tk) continue; } catch { continue; }

                        float dist = Vector2.Distance(own, tc.city_center);
                        if (dist > MAX_DISTANCE) continue;

                        int tw = 0;
                        try { tw = tc.countWarriors(); } catch { }
                        if (tw > pOwnWarriors * TARGET_ARMY_RATIO_MAX) continue;

                        float value = LootValue(tc);
                        if (value <= 0.01f) continue;

                        // 越近越肥 → 分越高
                        float score = value / (1f + dist / MAX_DISTANCE);
                        if (score > pScore)
                        {
                            pScore = score;
                            pTargetK = tk;
                            pTargetCity = tc;
                        }
                    }
                }
            }
            catch { }

            return pTargetCity != null;
        }

        private static float LootValue(City pCity)
        {
            float v = 0f;
            try
            {
                v += pCity.countHomeless() * 1.0f;
                v += LivestockSystem.CountLivestockForCity(pCity) * 1.0f;
                v += pCity.countFoodTotal() / 20f;
                v += pCity.getResourcesAmount("gold") / 20f;
            }
            catch { }
            return v;
        }

        // ═══════════ 开始劫掠 ═══════════

        private static bool StartRaid(Kingdom pRaiderK, City pRaiderCity, Kingdom pTargetK, City pTargetCity,
                                      int pYear, int pOwnWarriors, int pTargetWarriors)
        {
            try
            {
                double now = WorldTime();
                var raid = new RaidState
                {
                    id = _nextId++,
                    raiderKingdomId = pRaiderK.getID(),
                    raiderCityId = pRaiderCity.getID(),
                    targetKingdomId = pTargetK.getID(),
                    targetCityId = pTargetCity.getID(),
                    startYear = pYear,
                    startTime = now,
                    endTime = now + RAID_MAX_MONTHS * SECONDS_PER_MONTH,
                    guard = pTargetWarriors
                };

                Actor leader = pRaiderCity.leader;
                raid.leaderId = leader != null ? leader.getID() : -1L;
                raid.raiderLeaderName = leader != null ? (leader.name ?? string.Empty) : string.Empty;
                try
                {
                    if (pRaiderCity.army != null && pRaiderCity.army.hasCaptain())
                    {
                        Actor cap = pRaiderCity.army.getCaptain();
                        if (cap != null) raid.raiderOfficerId = cap.getID();
                    }
                }
                catch { }

                raid.victimLeaderId = pTargetCity.leader != null ? pTargetCity.leader.getID() : -1L;
                try
                {
                    if (pTargetCity.army != null && pTargetCity.army.hasCaptain())
                    {
                        Actor cap = pTargetCity.army.getCaptain();
                        if (cap != null) raid.victimOfficerId = cap.getID();
                    }
                }
                catch { }

                // 劫掠队：太守 + 60% 战士（至少 3 人）
                int want = Math.Max(MIN_WARRIORS, (int)Math.Ceiling(pOwnWarriors * PARTY_RATIO));
                List<Actor> party = PickParty(pRaiderCity, want, leader);
                if (party.Count == 0) return false;

                raid.force = party.Count;

                // 传送到目标城
                List<WorldTile> spots = PickTiles(pTargetCity, party.Count);
                if (spots.Count == 0) return false;

                for (int i = 0; i < party.Count; i++)
                {
                    Actor a = party[i];
                    try
                    {
                        a.setCurrentTilePosition(spots[i % spots.Count]);
                        a.data.set(KeyRaidId, raid.id);
                    }
                    catch { }
                }

                _raids[raid.id] = raid;
                Started++;

                try { pRaiderCity.data.set(KeyLastRaidYear, pYear); } catch { }

                string leaderName = leader != null ? leader.name : "无";
                ExtLog.Info($"Raid: [{pRaiderCity.name}] 太守[{leaderName}] 率 {party.Count} 人入寇 [{pTargetCity.name}]" +
                            $"（守军 {pTargetWarriors}，关系 {OpinionSystem.Label(OpinionSystem.GetState(pRaiderK, pTargetK))}），半年内结算");
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("Raid.StartRaid: " + e.Message);
                return false;
            }
        }

        private static List<Actor> PickParty(City pCity, int pWant, Actor pLeader)
        {
            var party = new List<Actor>();
            try
            {
                if (pLeader != null && pLeader.data != null && party.Count < pWant) party.Add(pLeader);

                IEnumerable<Actor> units = pCity.getUnits();
                if (units == null) return party;

                foreach (Actor a in units)
                {
                    if (party.Count >= pWant) break;
                    if (a == null || a.data == null || a == pLeader) continue;
                    try { if (!a.isAlive() || !a.isWarrior()) continue; } catch { continue; }
                    party.Add(a);
                }
            }
            catch { }
            return party;
        }

        private static List<WorldTile> PickTiles(City pCity, int pWant)
        {
            var result = new List<WorldTile>();
            try
            {
                List<TileZone> zones = pCity.zones;
                if (zones == null || zones.Count == 0) return result;

                var ground = new List<WorldTile>();
                for (int zi = 0; zi < zones.Count; zi++)
                {
                    TileZone z = zones[zi];
                    if (z == null || z.tiles == null) continue;
                    WorldTile[] tiles = z.tiles;
                    for (int ti = 0; ti < tiles.Length; ti++)
                    {
                        WorldTile t = tiles[ti];
                        if (t == null) continue;
                        TileTypeBase ty = null;
                        try { ty = t.Type; } catch { }
                        if (ty == null || ty.liquid || ty.ocean) continue;
                        ground.Add(t);
                    }
                }

                if (ground.Count == 0) return result;

                int want = Math.Min(pWant, ground.Count);
                int guard = 0;
                while (result.Count < want && guard++ < ground.Count * 3)
                {
                    WorldTile t = ground[Rng.Next(ground.Count)];
                    if (!result.Contains(t)) result.Add(t);
                }
            }
            catch { }
            return result;
        }

        // ═══════════ 笔刷（测试用，宗法制工具栏）═══════════

        /// <summary>
        /// 笔刷点击城市：游牧城市 → 由它发动（自动选目标）；其他城市 → 最近的游牧城市来劫掠它。
        /// 忽略年度概率/关系/冷却/兵力比等软门槛，仍走完整 StartRaid。
        /// </summary>
        public static void TryBrushRaid(City pClicked)
        {
            try
            {
                if (pClicked == null || pClicked.isRekt() || !pClicked.isAlive()) return;

                Kingdom clickK = pClicked.kingdom;
                City raider = null, target = null;

                bool clickNomadic = false;
                try { clickNomadic = clickK != null && StateKindSystem.IsNomadic(clickK); } catch { }

                int cw = 0;
                try { cw = pClicked.countWarriors(); } catch { }

                try
                {
                    ExtLog.Info($"RaidBrush: 点击 [{pClicked.name}]（游牧={clickNomadic}，太守={(pClicked.leader != null)}，兵={cw}）");
                }
                catch { }

                // 笔刷：太守在 且 有兵（≥1）才可发动；不然会变成太守单人送死
                bool clickedCanRaid = clickNomadic && pClicked.leader != null && cw > 0;

                if (clickNomadic && !clickedCanRaid)
                {
                    try { WorldTip.showNowTop($"劫掠笔刷：[{pClicked.name}] 没有可出战的兵（或太守），无法发动。", false); } catch { }
                    return;
                }

                if (clickedCanRaid)
                {
                    raider = pClicked;
                    target = PickAnyTarget(clickK, pClicked);
                    if (target == null)
                    {
                        try { WorldTip.showNowTop("劫掠笔刷：没有可劫掠的目标城市。", false); } catch { }
                        return;
                    }
                }
                else
                {
                    raider = FindNearestNomadicCity(pClicked);
                    target = pClicked;
                    if (raider == null)
                    {
                        try { WorldTip.showNowTop("劫掠笔刷：找不到可发动的游牧城市（需游牧国且有太守或兵）。", false); } catch { }
                        ExtLog.Info("RaidBrush: 未找到可发动的游牧城市（需要：游牧国 + 太守或兵）");
                        return;
                    }
                }

                // 已在劫掠中？
                foreach (var r in _raids.Values)
                {
                    if (r == null || r.resolved) continue;
                    if (r.raiderCityId == raider.getID() || r.targetCityId == target.getID())
                    {
                        try { WorldTip.showNowTop("劫掠笔刷：该城（或目标）已在劫掠中。", false); } catch { }
                        return;
                    }
                }

                int year = CurrentYear();

                // 冷却：同一发起城 1 年内只能劫掠一次（笔刷也要守冷却，用户 2026-12-14 定）
                int lastYear = -9999;
                try { raider.data.get(KeyLastRaidYear, out lastYear, -9999); } catch { }
                if (year - lastYear < COOLDOWN_YEARS)
                {
                    try
                    {
                        WorldTip.showNowTop(
                            $"劫掠笔刷：[{raider.name}] 冷却中（上次劫掠 {lastYear} 年，需间隔 {COOLDOWN_YEARS} 年）。", false);
                    }
                    catch { }
                    return;
                }

                int ownW = 0, targetW = 0;
                try { ownW = raider.countWarriors(); } catch { }
                try { targetW = target.countWarriors(); } catch { }

                bool ok = StartRaid(raider.kingdom, raider, target.kingdom, target, year, ownW, targetW);
                try
                {
                    WorldTip.showNowTop(ok
                        ? $"劫掠笔刷：[{raider.name}] 入寇 [{target.name}]。"
                        : "劫掠笔刷：发动失败（检查太守/兵力）。", false);
                }
                catch { }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Raid.TryBrushRaid: " + e.Message);
            }
        }

        /// <summary>笔刷用：忽略关系/兵力/距离门槛，按「肥瘦 ÷ 距离」挑一个其他文明国家的城市。</summary>
        private static City PickAnyTarget(Kingdom pRaiderK, City pRaiderCity)
        {
            City best = null;
            float bestScore = float.NegativeInfinity;

            try
            {
                List<Kingdom> list = World.world.kingdoms.list;
                if (list == null) return null;

                Vector2 own = pRaiderCity.city_center;

                for (int i = 0; i < list.Count; i++)
                {
                    Kingdom tk = list[i];
                    if (tk == null || tk == pRaiderK) continue;
                    if (!IsAliveKingdom(tk)) continue;
                    try { if (!tk.isCiv() || tk.wild) continue; } catch { continue; }

                    List<City> cities = tk.cities;
                    if (cities == null) continue;

                    for (int ci = 0; ci < cities.Count; ci++)
                    {
                        City tc = cities[ci];
                        if (tc == null || tc.data == null) continue;
                        try { if (tc.isRekt() || !tc.isAlive() || tc.kingdom != tk) continue; } catch { continue; }

                        float value = LootValue(tc);
                        if (value <= 0.01f) continue;

                        float dist = Vector2.Distance(own, tc.city_center);
                        float score = value / (1f + dist / MAX_DISTANCE);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            best = tc;
                        }
                    }
                }
            }
            catch { }

            return best;
        }

        /// <summary>笔刷用：找离目标城最近的、可发动的游牧城市（不同国、太守在、兵 ≥ 3）。</summary>
        private static City FindNearestNomadicCity(City pTarget)
        {
            City best = null;
            float bestDist = float.MaxValue;

            try
            {
                List<Kingdom> list = World.world.kingdoms.list;
                if (list == null) return null;

                Vector2 tp = pTarget.city_center;

                for (int i = 0; i < list.Count; i++)
                {
                    Kingdom k = list[i];
                    if (k == null || k == pTarget.kingdom) continue;
                    if (!IsAliveKingdom(k)) continue;
                    try { if (!k.isCiv()) continue; if (!StateKindSystem.IsNomadic(k)) continue; } catch { continue; }

                    List<City> cities = k.cities;
                    if (cities == null) continue;

                    for (int ci = 0; ci < cities.Count; ci++)
                    {
                        City c = cities[ci];
                        if (c == null || c.data == null) continue;
                        try { if (c.isRekt() || !c.isAlive() || c.kingdom != k) continue; } catch { continue; }

                        int w = 0;
                        try { w = c.countWarriors(); } catch { }
                        // 笔刷：太守在 且 有兵（至少 1 个）
                        if (c.leader == null || w <= 0) continue;

                        float d = Vector2.Distance(tp, c.city_center);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            best = c;
                        }
                    }
                }
            }
            catch { }

            return best;
        }

        // ═══════════ 战损统计 ═══════════

        /// <summary>有人死亡（RaidPatch 前缀 Actor.die 调用）。</summary>
        public static void NoteDeath(Actor pActor, AttackType pType = AttackType.Other)
        {
            if (pActor == null || pActor.data == null || _raids.Count == 0) return;

            try
            {
                long actorId = pActor.getID();
                long raidId = GetRaidId(pActor);
                long cityId = -1L;
                try { if (pActor.city != null) cityId = pActor.city.getID(); } catch { }

                bool isWarrior = false;
                try { isWarrior = pActor.isWarrior(); } catch { }

                foreach (var r in new List<RaidState>(_raids.Values))
                {
                    if (r == null || r.resolved) continue;

                    // 劫掠方：队员，或太守/都尉
                    bool isParty = raidId > 0L && raidId == r.id;
                    bool isLeader = actorId == r.leaderId || actorId == r.raiderOfficerId;

                    if (isParty || (isLeader && cityId == r.raiderCityId))
                    {
                        if (!r.countedDeathIds.Add(actorId)) continue;
                        r.raiderDeaths++;
                        int c0;
                        r.raiderDeathTypes.TryGetValue(pType, out c0);
                        r.raiderDeathTypes[pType] = c0 + 1;
                        if (actorId == r.leaderId) r.raiderLeaderDead = true;
                        if (actorId == r.raiderOfficerId) r.raiderOfficerDead = true;
                        continue;
                    }

                    // 被掠方：目标城的军人 / 平民
                    if (cityId == r.targetCityId)
                    {
                        if (!r.countedDeathIds.Add(actorId)) continue;
                        if (isWarrior) r.victimWarriorDeaths++;
                        else r.victimCivilianDeaths += 1.0;   // 计 0.5 分（见计分）
                        int c1;
                        r.victimDeathTypes.TryGetValue(pType, out c1);
                        r.victimDeathTypes[pType] = c1 + 1;
                        if (actorId == r.victimLeaderId) r.victimLeaderDead = true;
                        if (actorId == r.victimOfficerId) r.victimOfficerDead = true;
                    }
                }
            }
            catch { }
        }

        /// <summary>房屋被毁（RaidPatch 前缀 Building.startDestroyBuilding 调用）。</summary>
        public static void NoteHouseDestroyed(Building pBuilding)
        {
            if (pBuilding == null || pBuilding.asset == null || _raids.Count == 0) return;

            try
            {
                if (!pBuilding.asset.can_be_living_house) return;

                City c = null;
                try { c = pBuilding.city; } catch { }
                if (c == null) return;

                long cityId = c.getID();
                long buildingId = pBuilding.getID();

                foreach (var r in _raids.Values)
                {
                    if (r == null || r.resolved) continue;
                    if (r.targetCityId != cityId) continue;
                    if (r.destroyedHouseIds.Add(buildingId)) r.victimHousesDestroyed++;
                }
            }
            catch { }
        }

        // ═══════════ 周期检查 & 结算 ═══════════

        public static void Tick()
        {
            if (!Enabled) return;

            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextTick) return;
                _nextTick = now + 0.5f;

                if (_raids.Count == 0) return;

                double wt = WorldTime();

                List<RaidState> done = null;
                foreach (var r in _raids.Values)
                {
                    if (r == null || r.resolved) continue;

                    bool timeout = wt >= r.endTime;
                    bool wiped = CountAliveParty(r) <= 0;
                    // 战损过半 → 撤退（免得全灭）
                    bool retreat = r.force > 0 && r.raiderDeaths >= Math.Max(1, r.force / 2);

                    if (timeout || wiped || retreat)
                    {
                        if (done == null) done = new List<RaidState>();
                        done.Add(r);
                    }
                }

                if (done != null)
                    for (int i = 0; i < done.Count; i++) ResolveRaid(done[i]);
            }
            catch (Exception e)
            {
                ExtLog.Debug("Raid.Tick: " + e.Message);
            }
        }

        private static int CountAliveParty(RaidState pRaid)
        {
            int n = 0;
            try
            {
                if (World.world == null || World.world.units == null) return 0;
                List<Actor> units = World.world.units.getSimpleList();
                if (units == null) return 0;

                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    if (a == null || a.data == null) continue;
                    if (GetRaidId(a) != pRaid.id) continue;
                    bool alive = false;
                    try { alive = a.isAlive(); } catch { }
                    if (alive) n++;
                }
            }
            catch { }
            return n;
        }

        private static void ResolveRaid(RaidState pRaid)
        {
            if (pRaid == null || pRaid.resolved) return;
            pRaid.resolved = true;
            _raids.Remove(pRaid.id);

            try
            {
                // 清掉存活队员标记
                try
                {
                    List<Actor> units = World.world.units.getSimpleList();
                    if (units != null)
                    {
                        for (int i = 0; i < units.Count; i++)
                        {
                            Actor a = units[i];
                            if (a == null || a.data == null) continue;
                            if (GetRaidId(a) == pRaid.id)
                            {
                                try { a.data.set(KeyRaidId, -1L); } catch { }
                            }
                        }
                    }
                }
                catch { }

                City raiderCity = GetCity(pRaid.raiderCityId);
                City targetCity = GetCity(pRaid.targetCityId);
                Kingdom raiderK = GetKingdom(pRaid.raiderKingdomId);
                Kingdom targetK = GetKingdom(pRaid.targetKingdomId);

                // ── 战果：被掠方损失分 − 劫掠方损失分 ──
                double victimScore = pRaid.victimWarriorDeaths * SCORE_VICTIM_WARRIOR
                                   + pRaid.victimCivilianDeaths * SCORE_VICTIM_CIVILIAN
                                   + pRaid.victimHousesDestroyed * SCORE_VICTIM_HOUSE
                                   + (pRaid.victimLeaderDead ? SCORE_LEADER : 0.0)
                                   + (pRaid.victimOfficerDead ? SCORE_LEADER : 0.0);

                double raiderScore = pRaid.raiderDeaths * 1.0
                                   + (pRaid.raiderLeaderDead ? SCORE_LEADER : 0.0)
                                   + (pRaid.raiderOfficerDead ? SCORE_LEADER : 0.0);

                double G = victimScore - raiderScore;
                double k = Math.Max(0.0, Math.Min(1.0, G / OUTCOME_FULL_SCORE));

                // ── 掠夺 ──
                int nHomeless = 0, nLivestock = 0, nGold = 0, nFood = 0;
                List<CapturedOffice> capturedNotables = null;
                if (targetCity != null && raiderCity != null && k > 0.0)
                {
                    nHomeless = TakeHomeless(targetCity, raiderCity, k, out capturedNotables);
                    int wantL = (int)Math.Floor(LivestockSystem.CountLivestockForCity(targetCity) * BASE_LIVESTOCK_RATIO * k);
                    if (wantL > CAP_LIVESTOCK) wantL = CAP_LIVESTOCK;
                    nLivestock = LivestockSystem.TransferLivestock(targetCity, raiderCity, wantL);
                    nGold = TakeGold(targetCity, raiderCity, k);
                    nFood = TakeFood(targetCity, raiderCity, k);
                }

                // ── 好感度 + 史官简报 ──
                if (raiderK != null && targetK != null)
                {
                    bool win = G > 0.0;
                    int delta = win ? OpinionSystem.DELTA_RAID_SUCCESS : OpinionSystem.DELTA_RAID_FAIL;
                    OpinionSystem.NoteRaid(raiderK, targetK, targetCity, delta, win);
                }

                // ── 被掠城忠诚 −10（记年份，本体/扩展忠诚项读取）──
                if (targetCity != null)
                {
                    try { targetCity.data.set(KeySackedYear, CurrentYear()); } catch { }
                }

                // ── 殖民地离心（需求21/2026-12-15）：殖民地被劫掠 / 宗主国被劫掠 → 本期限离心 +3（到期影响续约）──
                try { ColonySystem.OnRaidResolved(raiderK, targetK, targetCity); } catch { }

                // ── 金钱外交（需求23）：记录被劫掠国 → 盟友慰问金 ──
                try { MoneyDiplomacySystem.NoteRaid(raiderK, targetK); } catch { }

                // ── 被掠国 25% 概率宣战 ──
                // 2026-12-15 修：原来用 WarTypeLibrary.spite —— 它是**总战**（1 国 vs 全世界）！
                //   20:42 局的 WarDiag 显示：每次劫掠宣战都变成 主守[?] 总战=True 的世界大战
                //   （守 = 全世界所有其它国）→ 求和（总战不可谈和）/赔款（败方必亡国）/和约 全部用不上，
                //   军费还摊到全世界。改为 normal（普通的两国战争），被掠国只向掠夺国宣战。
                if (raiderK != null && targetK != null && !raiderK.isInWarWith(targetK))
                {
                    try
                    {
                        if (Rng.NextDouble() < WAR_CHANCE)
                        {
                            WarTypeAsset wt = WarTypeLibrary.normal != null ? WarTypeLibrary.normal : WarTypeLibrary.spite;
                            World.world.diplomacy.startWar(targetK, raiderK, wt, false);
                            DeclaredWar++;
                            ExtLog.Info($"Raid: [{targetK.name}] 不甘受掠，对 [{raiderK.name}] 宣战（{WAR_CHANCE * 100:0}%，普通战争）");
                        }
                    }
                    catch { }
                }

                if (G > 0.0) Sacked++;

                // 史官：重大劫掠（掠财富≥10 或 毁屋≥10 或 掠人≥5；每个掠夺国每年至多 1 条）
                try
                {
                    ZongFaZhiExt.Chronicle.Ext1Chronicle.RaidSacked(raiderK, targetK, raiderCity, targetCity,
                        nGold, (int)Math.Round((double)pRaid.victimHousesDestroyed), nHomeless,
                        pRaid.leaderId, pRaid.raiderLeaderName);
                }
                catch { }

                // 2026-12-19：被掠的职官两边本纪同载（视角不同、内容一致）。
                if (capturedNotables != null && capturedNotables.Count > 0)
                {
                    try
                    {
                        NoteCapturedInAnnals(raiderK, targetK, raiderCity, targetCity,
                            pRaid.raiderLeaderName, capturedNotables);
                    }
                    catch { }
                }

                Finished++;

                string rName = raiderCity != null ? raiderCity.name : "?";
                string tName = targetCity != null ? targetCity.name : "?";

                bool success = G > 0.0;

                ExtLog.Info($"Raid: [{rName}] 劫掠 [{tName}] {(success ? "成功" : "失败")} —— 战果 {G:0.0}（被掠损失 {victimScore:0.0} − 劫掠损失 {raiderScore:0.0}）" +
                            $" → 系数 {k:0.00}；掠走 无家可归者 {nHomeless}、牲畜 {nLivestock}、财富 {nGold}、食物 {nFood}。" +
                            $"（军人死 {pRaid.victimWarriorDeaths}、平民死 {(int)Math.Round(pRaid.victimCivilianDeaths)}、毁屋 {pRaid.victimHousesDestroyed}、" +
                            $"劫掠方战损 {pRaid.raiderDeaths}{DeathTypeText(pRaid.raiderDeathTypes)}）");

                try
                {
                    WorldTip.showNowTop(success
                        ? $"劫掠成功：[{rName}] 掠 [{tName}] —— 无家可归者 {nHomeless}、牲畜 {nLivestock}、财富 {nGold}、食物 {nFood}（战果 +{G:0.0}）"
                        : $"劫掠失败：[{rName}] 攻 [{tName}] 受挫（战果 {G:0.0}），未掠得物资。", false);
                }
                catch { }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Raid.ResolveRaid: " + e.Message);
            }
        }

        private static string DeathTypeText(Dictionary<AttackType, int> pTypes)
        {
            if (pTypes == null || pTypes.Count == 0) return string.Empty;
            var sb = new System.Text.StringBuilder("；死因：");
            bool first = true;
            foreach (var kv in pTypes)
            {
                if (!first) sb.Append('、');
                sb.Append(kv.Key).Append(' ').Append(kv.Value);
                first = false;
            }
            return sb.ToString();
        }

        // ═══════════ 掠夺实施 ═══════════

        /// <summary>2026-12-19：被掠走并失去原职者（供两边本纪记述）。</summary>
        private sealed class CapturedOffice
        {
            internal string name = string.Empty;
            internal string lostTitle = string.Empty;
            internal bool wasKing;
        }

        private static int TakeHomeless(City pVictim, City pRaider, double pK, out List<CapturedOffice> pCaptured)
        {
            pCaptured = null;
            int moved = 0;
            try
            {
                int want = (int)Math.Floor(pVictim.countHomeless() * BASE_HOMELESS_RATIO * pK);
                if (want > CAP_HOMELESS) want = CAP_HOMELESS;
                if (want <= 0) return 0;

                var picked = new List<Actor>();
                IEnumerable<Actor> units = pVictim.getUnits();
                if (units == null) return 0;

                foreach (Actor a in units)
                {
                    if (picked.Count >= want) break;
                    if (a == null || a.data == null || a.asset == null) continue;
                    if (a.asset.is_boat) continue;
                    bool alive = false; try { alive = a.isAlive(); } catch { }
                    if (!alive) continue;
                    bool house = true; try { house = a.hasHouse(); } catch { }
                    if (house) continue;
                    picked.Add(a);
                }

                List<WorldTile> spots = PickTiles(pRaider, picked.Count);
                List<CapturedOffice> captured = new List<CapturedOffice>();
                // 2026-12-16 晚：被掠事实（列传「遭际」）—— 记下原城/掠入城 与国名
                string vicCity = pVictim.name ?? string.Empty;
                long vicKid = -1L;
                string vicKName = string.Empty;
                try { if (pVictim.kingdom != null) { vicKid = pVictim.kingdom.getID(); vicKName = pVictim.kingdom.name ?? string.Empty; } } catch { }
                string raidCity = pRaider.name ?? string.Empty;
                long raidKid = -1L;
                string raidKName = string.Empty;
                try { if (pRaider.kingdom != null) { raidKid = pRaider.kingdom.getID(); raidKName = pRaider.kingdom.name ?? string.Empty; } } catch { }
                for (int i = 0; i < picked.Count; i++)
                {
                    Actor a = picked[i];
                    try
                    {
                        long aid = a.data != null ? a.data.id : -1L;
                        string an = string.Empty;
                        try { an = a.getName() ?? string.Empty; } catch { }
                        if (an.Length == 0) { try { an = a.name ?? string.Empty; } catch { } }
                        // 2026-12-19：被掠前有职位（国王/太守/都尉）→ 失原职、成普通平民；与掠走同时落账。
                        bool capturedKing = pVictim.kingdom != null && pVictim.kingdom.data != null && pVictim.kingdom.king == a;
                        string lostTitle = string.Empty;
                        try { lostTitle = AbductionOfficeService.StripOnAbduction(a, pVictim, pRaider); } catch { }
                        if (lostTitle.Length > 0)
                            captured.Add(new CapturedOffice { name = an, lostTitle = lostTitle, wasKing = capturedKing });
                        a.joinCity(pRaider);
                        if (spots.Count > 0) a.setCurrentTilePosition(spots[i % spots.Count]);
                        moved++;
                        if (aid >= 0L)
                        {
                            try
                            {
                                ZongFaZhiExt.Chronicle.Ext1Chronicle.NoteDisplaced(aid, an,
                                    vicKid, vicKName, raidKid, raidKName, vicCity, raidCity);
                            }
                            catch { }
                            if (!string.IsNullOrEmpty(lostTitle))
                            {
                                try { LineageLedger.RecordDisplacementLoss(aid, CurrentYear(), lostTitle); } catch { }
                            }
                        }
                    }
                    catch { }
                }
                pCaptured = captured;
            }
            catch { }
            return moved;
        }

        /// <summary>
        /// 2026-12-19：被掠职官的两边本纪句——
        ///   掠入国（唐部落）：太守秦容贞掠焦部之上党镇，得焦部王吕崇黎，失王位。／得X，失上党镇太守之职。
        ///   原国（焦部）非王官：唐部落太守秦容贞入寇上党镇，X被掠，失上党镇太守之职。
        /// （被掠的国王本人那一任已有「为唐部落所掠，失王位。」，不再重复写原国句。）
        /// </summary>
        private static void NoteCapturedInAnnals(Kingdom raiderK, Kingdom victimK, City raiderCity, City targetCity,
            string leaderName, List<CapturedOffice> captured)
        {
            if (raiderK == null || victimK == null || captured == null || captured.Count == 0) return;
            int year = CurrentYear();
            string rn = raiderK.name ?? string.Empty;
            string vn = victimK.name ?? string.Empty;
            string vc = targetCity != null ? (targetCity.name ?? string.Empty) : string.Empty;
            string lead = (leaderName ?? string.Empty).Trim();
            string raiderHead = rn + (lead.Length > 0 ? "太守" + lead : string.Empty);
            string victimHead = lead.Length > 0 ? "太守" + lead : string.Empty;
            for (int i = 0; i < captured.Count; i++)
            {
                CapturedOffice c = captured[i];
                if (c == null || string.IsNullOrEmpty(c.name)) continue;
                if (c.wasKing)
                {
                    LineageLedger.AddAnnalEventForKingdom(raiderK, year,
                        raiderHead + "掠" + vn + "之" + vc + "，得" + vn + "王" + c.name + "，失王位。");
                }
                else
                {
                    LineageLedger.AddAnnalEventForKingdom(raiderK, year,
                        raiderHead + "掠" + vn + "之" + vc + "，得" + c.name + "，失" + c.lostTitle + "。");
                    LineageLedger.AddAnnalEventForKingdom(victimK, year,
                        rn + victimHead + "入寇" + vc + "，" + c.name + "被掠，失" + c.lostTitle + "。");
                }
            }
        }

        private static int TakeGold(City pVictim, City pRaider, double pK)
        {
            int taken = 0;
            try
            {
                int avail = pVictim.getResourcesAmount("gold");
                int want = (int)Math.Floor(avail * BASE_GOLD_RATIO * pK);
                if (want > CAP_GOLD) want = CAP_GOLD;
                if (want <= 0) return 0;

                pVictim.takeResource("gold", want);
                try { pRaider.addResourcesToRandomStockpile("gold", want); } catch { }
                taken = want;
            }
            catch { }
            return taken;
        }

        private static int TakeFood(City pVictim, City pRaider, double pK)
        {
            int taken = 0;
            try
            {
                int totalFood = pVictim.countFoodTotal();
                int want = (int)Math.Floor(totalFood * BASE_FOOD_RATIO * pK);
                if (want > CAP_FOOD) want = CAP_FOOD;
                if (want <= 0) return 0;

                HashSet<string> ids = null;
                try { ids = pVictim.getMainSubspecies().getAllowedFoodByDiet(); } catch { }
                if (ids == null) return 0;

                int remaining = want;
                foreach (string fid in ids)
                {
                    if (remaining <= 0) break;
                    if (string.IsNullOrEmpty(fid)) continue;

                    int avail = 0;
                    try { avail = pVictim.getResourcesAmount(fid); } catch { }
                    if (avail <= 0) continue;

                    int take = Math.Min(remaining, avail);
                    try
                    {
                        pVictim.takeResource(fid, take);
                        pRaider.addResourcesToRandomStockpile(fid, take);
                        remaining -= take;
                        taken += take;
                    }
                    catch { }
                }
            }
            catch { }
            return taken;
        }

        // ═══════════ 随机数 ═══════════

        private static readonly System.Random Rng = new System.Random();

        public static string Stat()
        {
            return $"劫掠 {Started} 次，结束 {Finished}，得手 {Sacked}，宣战 {DeclaredWar}";
        }
    }

    internal sealed class RaidState
    {
        public long id;
        public long raiderKingdomId, raiderCityId, targetKingdomId, targetCityId;
        public long leaderId = -1L, raiderOfficerId = -1L;
        public string raiderLeaderName = string.Empty;   // 2026-12-18：掠劫主事太守名（→ 列传事迹）
        public long victimLeaderId = -1L, victimOfficerId = -1L;
        public int startYear;
        public double startTime, endTime;
        public int force, guard;

        // 战果计数
        public int raiderDeaths;
        public bool raiderLeaderDead, raiderOfficerDead;
        public int victimWarriorDeaths;
        public double victimCivilianDeaths;   // 人数（计分时 ×0.5）
        public int victimHousesDestroyed;
        public bool victimLeaderDead, victimOfficerDead;

        public bool resolved;
        public readonly HashSet<long> countedDeathIds = new HashSet<long>();
        public readonly HashSet<long> destroyedHouseIds = new HashSet<long>();
        public readonly Dictionary<AttackType, int> raiderDeathTypes = new Dictionary<AttackType, int>();
        public readonly Dictionary<AttackType, int> victimDeathTypes = new Dictionary<AttackType, int>();
    }
}
