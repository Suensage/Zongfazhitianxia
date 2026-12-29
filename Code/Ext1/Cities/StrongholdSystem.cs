using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.States;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 需求22：据点（Stronghold）—— 新城市大类（2026-12-15 用户定）。
    ///
    /// ═══ 规则 ═══
    ///
    ///   ① 面积上限 = 正常城市的 1/10（正常扩张有效半径 9.75 格≈300 zone；据点半径 3 格≈29 zone≈10%）
    ///   ② **不计入城市数量**（`Kingdom.countCities` 减据点；`getMaxCities` 加据点；商业国/殖民地/游牧/单城国/国家性质判定都排除据点）
    ///   ③ 王国扩张（已有国家建新城）有 1/3 概率建成据点（见 CommercialCitySystem.NewCityPostfix）
    ///   ④ 本城居民上限 10（`getPopulationMaximum` → min(10)；驻军另算：`warrior_slots` 固定 ≥ 20，
    ///      每年从本国其他城市自动抽调战士补驻军；居民超出 10 的迁往本国其他城市）
    ///   ⑤ 无法建立风车和市场（FarmSystem.WindmillBlockPrefix 拦 `type_windmill` + `type_market`）
    ///   ⑥ 农田 ≤ 辖区 × 1/10（正常农耕上限同口径；FarmPlotPlanner 的 cap/trim + 清原版扩田池）
    ///
    /// ═══ 其他 ═══
    ///   · 据点只做「城市性质」，国家性质永不=据点（AutoClassify 不计据点人口/城市数）
    ///   · 三档固定「直属」（CityNaturalization.GetTier）→ 反叛概率 0、军队系数 1.0
    ///   · 据点被叛乱/崩裂/鼓舞拉出去独立时：先转普通农耕城再建国（避免出现「只有据点的国家」）
    ///   · 被占领仍是据点；商业国/殖民地占据点不算城市数（不触发殖民地/不超限）
    ///
    /// ═══ 挂点 ═══
    ///   City.addZone prefix               → 面积硬上限（半径 3 格 / 32 zone）
    ///   City.getZoneRange postfix         → 扩张目标半径 4（×0.75 = 3）
    ///   City.getPopulationMaximum postfix → 居民上限 10
    ///   City.updateCityStatus postfix     → warrior_slots ≥ 20（驻军名额）
    ///   City.makeOwnKingdom prefix        → 据点脱离前先转普通农耕城
    ///   Kingdom.countCities postfix       → 不计据点
    ///   Kingdom.getMaxCities postfix      → 据点不占城市上限
    /// ═══
    /// </summary>
    internal static class StrongholdSystem
    {
        public static bool Enabled = true;

        // ── 参数 ──
        /// <summary>
        /// 王国扩张建新城时，建成据点的概率。
        /// 2026-12-16 晚（用户定「扩张建新城只会建立据点」）：2/3 → **1（100%）**。
        /// 普通新城只能由据点 10 年后升级（TryUpgradeToCity）得来；新国家首城保持原样（例外）。
        /// </summary>
        public const float FOUND_CHANCE = 1f;
        /// <summary>据点面积上限半径（zone 坐标；正常城市有效半径 9.75 → 1/10 面积 ≈ 3.08）。</summary>
        public const float ZONE_CAP_RADIUS = 3f;
        /// <summary>据点 zone 数上限（半径 3 → 约 29 个）。</summary>
        public const int ZONE_CAP = 32;
        /// <summary>据点居民上限（不含驻军）。</summary>
        public const int POP_MAX = 10;
        /// <summary>据点驻军名额上限（从本国其他城市抽调）。</summary>
        public const int GARRISON_CAP = 20;

        // ── 补给（2026-12-15 追加）──
        /// <summary>每人每年口粮（与 NomadEconomy.FOOD_TARGET_PER_POP 同口径 = 3 单位/人·年）。</summary>
        public const float FOOD_PER_POP_YEAR = 3f;
        /// <summary>据点每年需要王国拨给的粮食 = 20 人 × 一年口粮 = 60。</summary>
        public const int FOOD_NEED = 60;
        /// <summary>从单个来源城调粮时给来源城保留的口粮。</summary>
        public const int FOOD_DONOR_RESERVE = 5;
        /// <summary>据点最低维持口粮（≈2 年消耗）：存粮 ≥ 此值即可维持，不废弃；只持续低于此值才计缺粮年。</summary>
        public const int FOOD_MIN = 20;
        /// <summary>连续缺粮多少年才废弃（给国家攒粮/调粮的宽限）。</summary>
        public const int FOOD_GRACE_YEARS = 2;
        /// <summary>建立时保底「军屯起步粮」：首次检查时存粮不足此值 → 直接补足（国家调拨优先）。</summary>
        public const int FOOD_INIT = 30;
        /// <summary>city.data：是否已给过军屯起步粮（0/1）。</summary>
        public const string KeyInitGiven = "ext1_stronghold_init";
        /// <summary>city.data：连续缺粮年数。</summary>
        public const string KeyLowFood = "ext1_stronghold_lowfood";
        /// <summary>city.data：无粮仓连续年数（建仓宽限）。</summary>
        public const string KeyNoStorage = "ext1_stronghold_nostorage";
        /// <summary>无粮仓时最多宽限几年（不计缺粮，给建仓时间）。</summary>
        public const int MAX_NO_STORAGE_YEARS = 3;

        // ── 扩为城市（2026-12-16 用户需求）──
        /// <summary>据点建立超过多少年后，每年尝试扩为城市。</summary>
        public const int UPGRADE_AGE_YEARS = 10;
        /// <summary>扩城需从国库拨的款（gold）。</summary>
        public const int UPGRADE_GOLD_COST = 40;   // 2026-12-16：100→60；2026-12-18 晚：60→40（穷国 国库可拨 0–5 + 余粮 53：60 永远差 1–7 → 154 年零扩张）；扩城粮抵 100%
        /// <summary>扣扩城款时每城保留的 gold（不抽穿）。</summary>
        public const int UPGRADE_GOLD_KEEP_PER_CITY = 5;
        /// <summary>扩城要求的最低存粮（= 满储备 60）。</summary>
        public const int UPGRADE_FOOD_MIN = FOOD_NEED;
        /// <summary>city.data：据点建立年份（建立当年免检，给 AI 建粮仓的时间）。</summary>
        public const string KeySince = "ext1_stronghold_since";
        /// <summary>据点城名后缀（2026-12-15 用户定：XX + 据点，如「临安据点」）。</summary>
        public const string NAME_SUFFIX = "据点";

        // ── 统计 ──
        public static int Foundings, Garrisoned, ResidentsMoved, BlockedZones, ConvertedOut;
        /// <summary>据点扩为城市的次数。</summary>
        public static int UpgradedToCity;
        public static int FoodSupplied, AbandonedNoFood, Abandoned;
        public static int BlockedMoves;
        public static int OrphansCleaned;
        /// <summary>正在被「据点哗变」割据的城 id（0=无）：此时 makeOwnKingdom 不再重复记「据点叛」+ 脱离计数。</summary>
        public static long MutinySeizingCity;

        private static bool _patched;
        private static int _year = int.MinValue;
        private static int _worldSeed = int.MinValue;

        public static void Reset()
        {
            _year = int.MinValue;
            _worldSeed = int.MinValue;
            Foundings = Garrisoned = ResidentsMoved = BlockedZones = ConvertedOut = 0;
            FoodSupplied = AbandonedNoFood = Abandoned = 0;
            BlockedMoves = 0;
            OrphansCleaned = 0;
            MutinySeizingCity = 0L;
            StrongholdMutiny.Reset();
        }

        public static string Stat()
        {
            return $"据点 {Foundings} 个，驻军抽调 {Garrisoned} 人，拨粮 {FoodSupplied}，居民迁出 {ResidentsMoved} 人，迁入拦截 {BlockedMoves} 次，缺粮废弃 {AbandonedNoFood} 次（共废弃 {Abandoned}），无主清理 {OrphansCleaned} 次，面积拦截 {BlockedZones} 次，脱离转城 {ConvertedOut} 次";
        }

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ① 面积硬上限
            try
            {
                MethodInfo m = typeof(City).GetMethod("addZone",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(StrongholdSystem), nameof(AddZonePrefix)));
                    ExtLog.Info($"Stronghold: 已挂 City.addZone（据点面积硬上限：半径 {ZONE_CAP_RADIUS} 格 / {ZONE_CAP} zone）");
                }
                else ExtLog.Warn("Stronghold: 未找到 City.addZone");
            }
            catch (Exception e) { ExtLog.Warn("Stronghold: addZone 挂载失败 " + e.Message); }

            // ② 扩张目标半径 4（×0.75 = 3）
            try
            {
                MethodInfo m = typeof(City).GetMethod("getZoneRange",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(StrongholdSystem), nameof(ZoneRangePostfix)));
                    ExtLog.Info("Stronghold: 已挂 City.getZoneRange（据点扩张半径 4）");
                }
                else ExtLog.Warn("Stronghold: 未找到 getZoneRange");
            }
            catch (Exception e) { ExtLog.Warn("Stronghold: getZoneRange 挂载失败 " + e.Message); }

            // ③ 居民上限 10
            try
            {
                MethodInfo m = typeof(City).GetMethod("getPopulationMaximum",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(StrongholdSystem), nameof(PopMaxPostfix)));
                    ExtLog.Info($"Stronghold: 已挂 City.getPopulationMaximum（据点居民上限 {POP_MAX}）");
                }
                else ExtLog.Warn("Stronghold: 未找到 getPopulationMaximum");
            }
            catch (Exception e) { ExtLog.Warn("Stronghold: getPopulationMaximum 挂载失败 " + e.Message); }

            // ④ 驻军名额（warrior_slots ≥ 20）
            try
            {
                MethodInfo m = typeof(City).GetMethod("updateCityStatus",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(StrongholdSystem), nameof(StatusPostfix)));
                    ExtLog.Info($"Stronghold: 已挂 City.updateCityStatus（据点 warrior_slots ≥ {GARRISON_CAP}）");
                }
                else ExtLog.Warn("Stronghold: 未找到 updateCityStatus");
            }
            catch (Exception e) { ExtLog.Warn("Stronghold: updateCityStatus 挂载失败 " + e.Message); }

            // ⑤ 据点脱离（叛乱/崩裂/鼓舞）前先转普通农耕城
            try
            {
                MethodInfo m = typeof(City).GetMethod("makeOwnKingdom",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(StrongholdSystem), nameof(MakeOwnKingdomPrefix)));
                    ExtLog.Info("Stronghold: 已挂 City.makeOwnKingdom（据点脱离 → 先转普通农耕城）");
                }
                else ExtLog.Warn("Stronghold: 未找到 makeOwnKingdom");
            }
            catch (Exception e) { ExtLog.Warn("Stronghold: makeOwnKingdom 挂载失败 " + e.Message); }

            // ⑤-a 居民上限 10：非战士居民不得迁入已满（≥10）的据点 → 改投最近同国城
            try
            {
                MethodInfo m = typeof(Actor).GetMethod("joinCity",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new Type[] { typeof(City) }, null);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(StrongholdSystem), nameof(JoinCityPrefix)));
                    ExtLog.Info("Stronghold: 已挂 Actor.joinCity（据点居民上限 10：居民迁入拦截 → 改投最近同国城）");
                }
                else ExtLog.Warn("Stronghold: 未找到 Actor.joinCity(City)");
            }
            catch (Exception e) { ExtLog.Warn("Stronghold: joinCity 挂载失败 " + e.Message); }

            // ⑤-b 据点城名：XX + 据点（城名在 newCityEvent → generateName 时才生成）
            try
            {
                MethodInfo m = typeof(City).GetMethod("generateName",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(StrongholdSystem), nameof(NamePostfix)));
                    ExtLog.Info("Stronghold: 已挂 City.generateName（据点城名加「据点」后缀）");
                }
                else ExtLog.Warn("Stronghold: 未找到 generateName");
            }
            catch (Exception e) { ExtLog.Warn("Stronghold: generateName 挂载失败 " + e.Message); }

            // ⑥ 不计入城市数量
            try
            {
                MethodInfo m = typeof(Kingdom).GetMethod("countCities",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(StrongholdSystem), nameof(CountCitiesPostfix)));
                    ExtLog.Info("Stronghold: 已挂 Kingdom.countCities（据点不计入城市数量）");
                }
                else ExtLog.Warn("Stronghold: 未找到 countCities");
            }
            catch (Exception e) { ExtLog.Warn("Stronghold: countCities 挂载失败 " + e.Message); }

            try
            {
                MethodInfo m = typeof(Kingdom).GetMethod("getMaxCities",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(StrongholdSystem), nameof(MaxCitiesPostfix)));
                    ExtLog.Info("Stronghold: 已挂 Kingdom.getMaxCities（据点不占城市上限）");
                }
                else ExtLog.Warn("Stronghold: 未找到 getMaxCities");
            }
            catch (Exception e) { ExtLog.Warn("Stronghold: getMaxCities 挂载失败 " + e.Message); }

            _patched = true;
        }

        // ═══════════ ① 面积上限 ═══════════

        private static bool AddZonePrefix(City __instance, TileZone __0)
        {
            if (!Enabled || __instance == null || __0 == null) return true;

            try
            {
                if (StateKindSystem.GetCityKind(__instance) != StateKind.Stronghold) return true;

                int count = 0;
                try { count = __instance.countZones(); } catch { }
                if (count >= ZONE_CAP)
                {
                    BlockedZones++;
                    if (BlockedZones <= 5 || (BlockedZones % 50) == 0)
                        ExtLog.Info($"Stronghold: [{__instance.name}] 面积上限拦截 —— zone 数 {count} ≥ {ZONE_CAP}（累计 {BlockedZones}）");
                    return false;
                }

                TileZone center = CenterZone(__instance);
                if (center != null)
                {
                    int dx = __0.x - center.x;
                    int dy = __0.y - center.y;
                    float r = ZONE_CAP_RADIUS;
                    if (dx * dx + dy * dy > r * r)
                    {
                        BlockedZones++;
                        if (BlockedZones <= 5 || (BlockedZones % 50) == 0)
                            ExtLog.Info($"Stronghold: [{__instance.name}] 面积上限拦截 —— zone({__0.x},{__0.y}) 距中心 ({dx},{dy}) 超出半径 {r}（zones {count}；累计 {BlockedZones}）");
                        return false;
                    }
                }
            }
            catch { }
            return true;
        }

        private static TileZone CenterZone(City pCity)
        {
            try
            {
                WorldTile t = pCity.getTile(false);
                if (t != null && t.zone != null) return t.zone;
            }
            catch { }
            try
            {
                List<TileZone> zs = pCity.zones;
                if (zs != null && zs.Count > 0) return zs[0];
            }
            catch { }
            return null;
        }

        // ═══════════ ② 扩张半径 ═══════════

        private static void ZoneRangePostfix(City __instance, ref int __result)
        {
            try
            {
                if (!Enabled || __instance == null) return;
                if (StateKindSystem.GetCityKind(__instance) != StateKind.Stronghold) return;
                if (__result > 4) __result = 4;
            }
            catch { }
        }

        // ═══════════ ③ 居民上限 10 ═══════════

        private static void PopMaxPostfix(City __instance, ref int __result)
        {
            try
            {
                if (!Enabled || __instance == null) return;
                if (StateKindSystem.GetCityKind(__instance) != StateKind.Stronghold) return;
                if (__result > POP_MAX) __result = POP_MAX;
            }
            catch { }
        }

        // ═══════════ ④ 驻军名额 ═══════════

        private static void StatusPostfix(City __instance)
        {
            try
            {
                if (!Enabled || __instance == null) return;
                if (StateKindSystem.GetCityKind(__instance) != StateKind.Stronghold) return;

                CityStatus st = __instance.status;
                if (st == null) return;
                if (st.warrior_slots < GARRISON_CAP) st.warrior_slots = GARRISON_CAP;
            }
            catch { }
        }

        // ═══════════ ⑤-0 每帧兜底：无主据点清理（2026-12-15）═══════════

        /// <summary>
        /// 每帧兜底（2026-12-15 修 NRE 洪流）：
        ///   ① 王国已注销/失效（kingdom == null / !exists / !isAlive）的据点 → 原版 City.update / AI 每帧 NRE；
        ///   ② 王国只剩据点、没有普通城（如 原版叛乱从据点起兵建国）→ 该国会成「无地之国」被注销 → 据点悬空。
        /// 处理：迁走城内单位到最近存活王国的普通城，再移除据点（王国无普通城时随后由本体按无地之国注销）。
        /// </summary>
        public static void FrameTick()
        {
            try
            {
                if (!Enabled) return;
                // 每 4 帧扫一次（2026-12-16 性能优化：无主据点清理延迟 ≤4 帧足够，别每帧遍历全部城）
                if ((Time.frameCount & 3) != 0) return;
                if (World.world == null || World.world.cities == null) return;

                List<City> cs = World.world.cities.list;
                if (cs == null || cs.Count == 0) return;

                for (int i = cs.Count - 1; i >= 0; i--)
                {
                    City c = cs[i];
                    if (c == null || c.data == null) continue;
                    if (StateKindSystem.GetCityKind(c) != StateKind.Stronghold) continue;

                    Kingdom k = null;
                    try { k = c.kingdom; } catch { }

                    bool orphan = k == null || k.data == null;
                    if (!orphan)
                    {
                        try { orphan = !k.exists || !k.isAlive() || k.isRekt(); } catch { orphan = true; }
                    }
                    if (orphan)
                    {
                        CleanOrphanStronghold(c, "王国已亡/失效");
                        continue;
                    }

                    // 王国只剩据点（无普通城）→ 废弃据点（避免该国被当无地之国注销后据点悬空）
                    if (CountNormalCities(k) == 0)
                    {
                        CleanOrphanStronghold(c, "王国无普通城");
                    }
                }
            }
            catch (Exception e) { ExtLog.Debug("Stronghold.FrameTick: " + e.Message); }
        }

        private static int CountNormalCities(Kingdom pKingdom)
        {
            int n = 0;
            try
            {
                List<City> cs = pKingdom.cities;
                if (cs == null) return 0;
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive() || c.kingdom != pKingdom) continue; } catch { continue; }
                    if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue;
                    n++;
                }
            }
            catch { }
            return n;
        }

        /// <summary>最近的「存活王国」的普通城（用于迁走无主据点里的单位）。</summary>
        private static City NearestAnyNormalCity(City pFrom)
        {
            try
            {
                List<City> cs = World.world.cities.list;
                if (cs == null) return null;
                Vector2 from = pFrom.city_center;
                City best = null;
                float bd = float.MaxValue;
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c == pFrom || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive()) continue; } catch { continue; }
                    if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue;
                    Kingdom k = null;
                    try { k = c.kingdom; } catch { }
                    if (k == null || k.data == null) continue;
                    try { if (!k.exists || !k.isAlive() || k.isRekt()) continue; } catch { continue; }
                    float d = Vector2.Distance(from, c.city_center);
                    if (d < bd) { bd = d; best = c; }
                }
                return best;
            }
            catch { return null; }
        }

        private static void CleanOrphanStronghold(City pCity, string pWhy)
        {
        try
        {
            if (pCity == null || pCity.data == null) return;
            // 据点清理先迁民、拆建筑再removeObject；在第一步之前先接管财政账户。
            try { Kingdom oldK = pCity.kingdom; if (oldK != null && oldK.data != null) ZongFaZhiExt.Economy.FiscalContinuitySystem.PreSettleBeforeExternalCleanup(oldK); } catch { }
            ZongFaZhiExt.Economy.FiscalContinuitySystem.PreSettleCityBeforeExternalCleanup(pCity);
            string nm = "";
                try { nm = pCity.name ?? "?"; } catch { }

                City dest = NearestAnyNormalCity(pCity);
                int moved = 0;
                if (dest != null)
                {
                    var units = new List<Actor>();
                    try { foreach (Actor a in pCity.getUnits()) if (a != null) units.Add(a); } catch { }
                    for (int i = 0; i < units.Count; i++)
                    {
                        Actor a = units[i];
                        try
                        {
                            if (a == null || a.asset == null) continue;
                            if (a.asset.is_boat) continue;
                            if (!a.isAlive()) continue;
                            a.joinCity(dest);
                            moved++;
                        }
                        catch { }
                    }
                }

                // 2026-12-18 报错修：无主据点清理前先拆建筑（同 AbandonStronghold / 游牧弃城）。
                //   原实现直接 cities.removeObject → 据点建筑 data 变 null 仍留在 zone 建筑集合 →
                //   下一 tick SimObjectsZones.checkBuildings→ChunkObjectContainer.addBuilding 读 pBuilding.data → NRE。
                int demolished = 0;
                try
                {
                    List<TileZone> zones = pCity.zones;
                    if (zones != null)
                    {
                        for (int zi = 0; zi < zones.Count; zi++)
                        {
                            TileZone z = zones[zi];
                            if (z == null || z.tiles == null) continue;
                            WorldTile[] tiles = z.tiles;
                            for (int ti = 0; ti < tiles.Length; ti++)
                            {
                                WorldTile t = tiles[ti];
                                if (t == null || !t.hasBuilding()) continue;
                                try { t.building.startDestroyBuilding(); demolished++; } catch { }
                            }
                        }
                    }
                }
                catch { }

                // 2026-12-24：无主据点清理此前没有本纪/实录；城亡须留史（移除前取原王国，避免 Hook 兜底只写「城废」）。
            try { ZongFaZhiExt.Chronicle.CityPerishedChronicle.Record(pCity.kingdom, pCity, "orphan"); } catch { }
            World.world.cities.removeObject(pCity);
            RefreshSmoothCityBordersAfterRemoval();
            OrphansCleaned++;
                ExtLog.Info($"Stronghold: [{nm}] 无主据点清理（{pWhy}）→ 迁 {moved} 单位至 [{(dest != null ? dest.name : "?")}] 并移除（拆建筑 {demolished}）");
            }
            catch (Exception e) { ExtLog.Warn("Stronghold.CleanOrphanStronghold: " + e.Message); }
        }

        /// <summary>
        /// 2026-12-29 实机报错修：同一帧清理郢都/辽东两座无主据点后，SmoothBorders.CityBorderMap
        /// 的红绘在Scan(0.15s间隔)前处理了dirtyEdges，colors里仍引用已被removeObject的City，
        /// Edge执行 entry.City.id / adjacent.City.id 抛NullReferenceException。
        /// 该缓存是SB私有实现，这里不修改SB源码；仅当它已加载时反射调用它自己的Scan，
        /// 立刻把已毁城的zone source/颜色索引归零并入reshape，令下一帧先Shape清零owner再算边。
        /// 无SB、无CityBorderMap或Scan改名都静默降级，绝不影响删城主流程。
        /// </summary>
        internal static void RefreshSmoothCityBordersAfterRemoval()
        {
            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int ai = 0; ai < assemblies.Length; ai++)
                {
                    Assembly assembly = assemblies[ai];
                    if (assembly == null) continue;
                    Type mapType = null;
                    try { mapType = assembly.GetType("SmoothBorders.CityBorderMap", false); } catch { }
                    if (mapType == null) continue;
                    MethodInfo scan = mapType.GetMethod("Scan", BindingFlags.Static | BindingFlags.NonPublic);
                    if (scan != null) scan.Invoke(null, null);
                    return;
                }
            }
            catch (Exception e)
            {
                try { ExtLog.Debug("Stronghold.RefreshSmoothCityBordersAfterRemoval: " + e.Message); } catch { }
            }
        }

        // ═══════════ ⑤ 据点脱离 → 先转普通农耕城 ═══════════

        private static void MakeOwnKingdomPrefix(City __instance)
        {
            try
            {
                if (!Enabled || __instance == null || __instance.data == null) return;
                if (StateKindSystem.GetCityKind(__instance) != StateKind.Stronghold) return;

                bool byMutiny = false;
                try { byMutiny = MutinySeizingCity != 0L && MutinySeizingCity == __instance.getID(); } catch { }
                if (byMutiny) MutinySeizingCity = 0L;

                StripNameSuffix(__instance);
                StateKindSystem.ForceCityKind(__instance, StateKind.Agrarian);
                ExtLog.Info($"Stronghold: [{__instance.name}] 据点脱离（叛乱/崩裂/鼓舞）→ 先转普通农耕城再建国");

                if (!byMutiny)
                {
                    ConvertedOut++;
                    // 史官：据点叛（本纪）—— 哗变割据 由 StrongholdMutiny 自己记，不重复
                    try { ZongFaZhiExt.Chronicle.Ext1Chronicle.StrongholdRevolt(__instance.kingdom, __instance); } catch { }
                }
            }
            catch { }
        }

        // ═══════════ ⑤-a 居民上限：迁入拦截 ═══════════

        /// <summary>
        /// 据点居民上限 10（2026-12-15 修）：
        ///   原版「居民搬家/难民投奔」直接 joinCity，不受 getPopulationMaximum 约束 → 据点居民常年 15–25。
        ///   这里拦非战士迁入：居民已 ≥10 时改投最近的本国非据点城。驻军（战士）、太守、国王 允许进。
        /// </summary>
        private static bool JoinCityPrefix(Actor __instance, City __0)
        {
            try
            {
                if (!Enabled || __instance == null || __0 == null || __0.data == null) return true;
                if (StateKindSystem.GetCityKind(__0) != StateKind.Stronghold) return true;

                City cur = null;
                try { cur = __instance.city; } catch { }
                if (ReferenceEquals(cur, __0)) return true;

                bool isWarrior = false;
                try { isWarrior = __instance.isWarrior(); } catch { }
                if (isWarrior) return true;   // 驻军（战士）允许，名额由 warrior_slots 管

                if (__0.leader != null && ReferenceEquals(__instance, __0.leader)) return true;
                Kingdom k = __0.kingdom;
                if (k != null && k.king != null && ReferenceEquals(__instance, k.king)) return true;

                int pop = 0; try { pop = __0.getPopulationPeople(); } catch { }
                int war = 0; try { war = __0.countWarriors(); } catch { }
                int residents = pop - war;
                if (residents < POP_MAX) return true;

                // 居民已满 → 改投最近的本国非据点城（没有就放行，不把人卡死）
                City dest = null;
                if (k != null && k.data != null) dest = FindTargetCity(k, __0);
                if (dest == null || ReferenceEquals(dest, __0)) return true;

                try
                {
                    __instance.joinCity(dest);
                    BlockedMoves++;
                    if (BlockedMoves <= 5 || (BlockedMoves % 100) == 0)
                        ExtLog.Info($"Stronghold: [{__0.name}] 居民已满 {residents}/{POP_MAX} → 拒绝迁入 [{__instance.name}] → 改投 [{dest.name}]（累计 {BlockedMoves}）");
                    return false;
                }
                catch { return true; }
            }
            catch { return true; }
        }

        // ═══════════ ⑤-b 据点城名：XX + 「据点」 ═══════════

        private static void NamePostfix(City __instance)
        {
            try
            {
                if (!Enabled || __instance == null || __instance.data == null) return;
                if (StateKindSystem.GetCityKind(__instance) != StateKind.Stronghold) return;

                string nm = "";
                try { nm = __instance.name; } catch { }
                if (string.IsNullOrEmpty(nm)) return;
                if (nm.EndsWith(NAME_SUFFIX, StringComparison.Ordinal)) return;

                string newName = nm + NAME_SUFFIX;
                try { __instance.setName(newName, true); } catch { }
                ExtLog.Info($"Stronghold: [{nm}] 据点命名 → [{newName}]");

                // 史官：筑据点
                try { ZongFaZhiExt.Chronicle.Ext1Chronicle.StrongholdFounded(__instance.kingdom, __instance); } catch { }
            }
            catch { }
        }

        /// <summary>去掉据点后缀（据点脱离→转普通农耕城时用）。</summary>
        private static void StripNameSuffix(City pCity)
        {
            try
            {
                if (pCity == null || pCity.data == null) return;
                string nm = "";
                try { nm = pCity.name; } catch { }
                if (string.IsNullOrEmpty(nm)) return;
                if (!nm.EndsWith(NAME_SUFFIX, StringComparison.Ordinal)) return;
                if (nm.Length <= NAME_SUFFIX.Length) return;

                string baseName = nm.Substring(0, nm.Length - NAME_SUFFIX.Length);
                try { pCity.setName(baseName, true); } catch { }
            }
            catch { }
        }

        // ═══════════ ⑥ 不计入城市数量 ═══════════

        private static void CountCitiesPostfix(Kingdom __instance, ref int __result)
        {
            try
            {
                if (__instance == null || __result <= 0) return;
                int n = StateKindSystem.CountStrongholds(__instance);
                if (n <= 0) return;
                __result -= n;
                if (__result < 0) __result = 0;
            }
            catch { }
        }

        private static void MaxCitiesPostfix(Kingdom __instance, ref int __result)
        {
            try
            {
                if (__instance == null) return;
                int n = StateKindSystem.CountStrongholds(__instance);
                if (n > 0) __result += n;
            }
            catch { }
        }

        // ═══════════ 年度：驻军抽调 / 居民超限迁出 / 诊断 ═══════════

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

                // 2026-12-16：清理「修粮仓」意外留下的损坏建筑（data/asset 为空的半成品）→ 否则 City.countFood 每帧 NRE 洪流
                try { CleanBrokenBuildings(); } catch { }

                List<Kingdom> ks = World.world.kingdoms.list;
                if (ks == null) return;

                for (int ki = 0; ki < ks.Count; ki++)
                {
                    Kingdom k = ks[ki];
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }

                    List<City> cs = k.cities;
                    if (cs == null) continue;

                    for (int ci = 0; ci < cs.Count; ci++)
                    {
                        City c = cs[ci];
                        if (c == null || c.data == null) continue;
                        try { if (c.isRekt() || !c.isAlive() || c.kingdom != k) continue; } catch { continue; }
                        if (StateKindSystem.GetCityKind(c) != StateKind.Stronghold) continue;

                        try { FillGarrison(k, c); } catch (Exception e) { ExtLog.Debug("Stronghold.FillGarrison: " + e.Message); }

                        // 补给：王国每年拨 20 人一年的粮（补足到 FOOD_NEED=60）；不够/调不到 → 废弃据点
                        bool abandoned = false;
                        try { abandoned = SupplyAndCheckFood(k, c, year); } catch (Exception e) { ExtLog.Debug("Stronghold.SupplyAndCheckFood: " + e.Message); }
                        if (abandoned) continue;

                        // 需求（2026-12-16）：据点建立 > 10 年 → 尝试扩为城市（商业国不扩；需 空地≥据点、粮足、国库够拨款）
                        try
                        {
                            if (TryUpgradeToCity(k, c, year)) continue;
                        }
                        catch (Exception ue) { ExtLog.Debug("Stronghold.TryUpgradeToCity: " + ue.Message); }

                        try { TrimResidents(k, c); } catch (Exception e) { ExtLog.Debug("Stronghold.TrimResidents: " + e.Message); }
                        try { Diag(k, c); } catch { }

                        // 需求24：军心 → 哗变（请饷 / 兵变割据 / 投敌 / 兵溃）
                        try { StrongholdMutiny.Process(k, c, year); }
                        catch (Exception me) { ExtLog.Debug("Stronghold.Mutiny: " + me.Message); }
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Stronghold.Tick: " + e.Message);
            }
        }

        /// <summary>从本国其他城市抽调战士补驻军（每次最多补到 GARRISON_CAP=20；来源城至少留 1 个守军）。</summary>
        private static void FillGarrison(Kingdom pKingdom, City pCity)
        {
            // 先纠正旧档/旧年留下的错籍：驻军城已是据点，军籍却还挂在原籍主军。
            RecallMisassignedGarrison(pCity);

            int cur = 0;
            try { cur = pCity.countWarriors(); } catch { }
            int need = GARRISON_CAP - cur;
            if (need <= 0) return;

            List<City> cities = pKingdom.cities;
            if (cities == null) return;

            int totalMoved = 0;

            for (int ci = 0; ci < cities.Count && need > 0; ci++)
            {
                City src = cities[ci];
                if (src == null || src == pCity || src.data == null) continue;
                try { if (src.isRekt() || !src.isAlive() || src.kingdom != pKingdom) continue; } catch { continue; }
                if (StateKindSystem.GetCityKind(src) == StateKind.Stronghold) continue;

                int srcWar = 0;
                try { srcWar = src.countWarriors(); } catch { }
                if (srcWar <= 1) continue;

                int avail = srcWar - 1;         // 来源城至少留 1 个守军
                if (avail > need) avail = need;

                int moved = 0;
                try
                {
                    List<Actor> cands = new List<Actor>();
                    foreach (Actor a in src.getUnits())
                    {
                        if (a == null || !a.isAlive()) continue;
                        try { if (a.asset != null && a.asset.is_boat) continue; } catch { }
                        if (!a.isWarrior()) continue;
                        // 2026-12-22：旁路军/中央军（国家常备军）不被据点抽走当驻军（否则中央军会被从都城抽空、军志/從征也记不上）
                        if (a.army != null && ZongFaZhiExt.Armies.AuxArmySystem.IsAux(a.army)) continue;
                        // 已是别城主军的在册成员（异常残留）不在此再抽；由对应城/本城归编处理。
                        try
                        {
                            City armyCity = a.army == null ? null : a.army.getCity();
                            if (armyCity != null && armyCity != src) continue;
                        }
                        catch { }
                        if (pKingdom.king != null && ReferenceEquals(a, pKingdom.king)) continue;
                        if (src.leader != null && ReferenceEquals(a, src.leader)) continue;
                        cands.Add(a);
                        if (cands.Count >= avail) break;
                    }

                    for (int i = 0; i < cands.Count && moved < avail; i++)
                    {
                        try
                        {
                            cands[i].joinCity(pCity);
                            // joinCity 只改城市隶属，不改 Actor.army。随军籍一并转回据点本城军：
                            // 已有本城军则归编；还没有本城军则先解除原主军军籍，留作本城战士待原版建军。
                            AttachToStrongholdArmy(cands[i], pCity);
                            moved++;
                        }
                        catch { }
                    }
                }
                catch { }

                if (moved > 0)
                {
                    totalMoved += moved;
                    need -= moved;
                    Garrisoned += moved;
                    ExtLog.Info($"Stronghold: [{pCity.name}] 驻军补充 → 从 [{src.name}] 调 {moved} 人（驻军 {cur + totalMoved - moved} → {cur + totalMoved} / {GARRISON_CAP}）");
                }
            }

            if (totalMoved > 0)
            {
                ExtLog.Info($"Stronghold: [{pCity.name}] 驻军 {cur} → {cur + totalMoved} / {GARRISON_CAP}（从本国其他城市抽调）");
            }
        }

        /// <summary>
        /// 据点本城军：只认 City.army 的主军，且绝不能是旁路/中央常备军。
        /// </summary>
        private static Army StrongholdArmy(City pCity)
        {
            try
            {
                Army army = pCity == null ? null : pCity.army;
                if (army == null || army.data == null || army.isRekt()
                    || ZongFaZhiExt.Armies.AuxArmySystem.IsAux(army)) return null;
                return army;
            }
            catch { return null; }
        }

        /// <summary>
        /// 把已改籍到据点的原主军战士转入本城军；若暂时还没本城军，先从原主军除籍，
        /// 防止其继续被原主军的队长/行军调走。只动普通主军，旁路/中央常备军已在前置排除。
        /// </summary>
        private static void AttachToStrongholdArmy(Actor pActor, City pCity)
        {
            if (pActor == null || pActor.data == null) return;
            try
            {
                Army old = pActor.army;
                Army target = StrongholdArmy(pCity);
                if (ReferenceEquals(old, target)) return;
                if (old != null && ZongFaZhiExt.Armies.AuxArmySystem.IsAux(old)) return;

                pActor.setArmy(target);
                if (!ReferenceEquals(pActor.army, target))
                {
                    ExtLog.Warn($"Stronghold: [{pCity.name}] 驻军归编失败 [{pActor.getName()}]（Army.setArmy 后军籍仍不符）");
                    return;
                }
                // 原军若正由该人带队，交给原版补选队长；空军由 ArmyManager 原清理回收。
                if (old != null) old.checkCaptainRemoval(pActor);
            }
            catch (Exception e)
            {
                ExtLog.Warn($"Stronghold: [{pCity.name}] 驻军归编异常 [{pActor.getName()}]：{e.Message}");
            }
        }

        /// <summary>
        /// 旧档里 FillGarrison 过去只 joinCity，留下「city=据点、army=原籍主军」的错籍。
        /// 每年据点检查时逐人把这些人收归本城军（没有本城军则先除原军籍）。只读选人，不改旁路/中央军。
        /// </summary>
        private static void RecallMisassignedGarrison(City pCity)
        {
            int reused = 0, detached = 0;
            try
            {
                IEnumerable<Actor> units = pCity.getUnits();
                if (units == null) return;
                Army target = StrongholdArmy(pCity);
                foreach (Actor a in units)
                {
                    if (a == null || a.data == null || a.isRekt() || !a.isAlive() || !a.isWarrior()) continue;
                    Army old = a.army;
                    if (old == null || ReferenceEquals(old, target)) continue;
                    if (ZongFaZhiExt.Armies.AuxArmySystem.IsAux(old)) continue;
                    try
                    {
                        a.setArmy(target);
                        if (!ReferenceEquals(a.army, target)) continue;
                        old.checkCaptainRemoval(a);
                        if (target != null) reused++; else detached++;
                    }
                    catch (Exception e) { ExtLog.Debug("Stronghold.RecallMisassignedGarrison: " + e.Message); }
                }
                if (reused > 0)
                    ExtLog.Info($"Stronghold: [{pCity.name}] 驻军归编 → {reused} 人从原主军转入本城军");
                if (detached > 0)
                    ExtLog.Info($"Stronghold: [{pCity.name}] 驻军待建本城军 → {detached} 人解除原主军军籍（仍为本城战士，原版建军时入本城军）");
            }
            catch (Exception e) { ExtLog.Debug("Stronghold.RecallMisassignedGarrison: " + e.Message); }
        }

        /// <summary>居民（非战士）超 10 的部分迁往本国最近的其它城市。</summary>
        private static void TrimResidents(Kingdom pKingdom, City pCity)
        {
            int pop = 0;
            try { pop = pCity.getPopulationPeople(); } catch { }
            int war = 0;
            try { war = pCity.countWarriors(); } catch { }
            int residents = pop - war;
            if (residents <= POP_MAX) return;

            City target = FindTargetCity(pKingdom, pCity);
            if (target == null) return;

            int over = residents - POP_MAX;
            int moved = 0;

            try
            {
                List<Actor> cands = new List<Actor>();
                foreach (Actor a in pCity.getUnits())
                {
                    if (a == null || !a.isAlive()) continue;
                    try { if (a.asset != null && a.asset.is_boat) continue; } catch { }
                    if (a.isWarrior()) continue;
                    if (pCity.leader != null && ReferenceEquals(a, pCity.leader)) continue;
                    if (pKingdom.king != null && ReferenceEquals(a, pKingdom.king)) continue;
                    cands.Add(a);
                    if (cands.Count >= over) break;
                }

                for (int i = 0; i < cands.Count && moved < over; i++)
                {
                    try
                    {
                        cands[i].joinCity(target);
                        moved++;
                    }
                    catch { }
                }
            }
            catch { }

            if (moved > 0)
            {
                ResidentsMoved += moved;
                ExtLog.Info($"Stronghold: [{pCity.name}] 居民超限 {residents}/{POP_MAX} → 迁 {moved} 人至 [{target.name}]");
            }
        }

        private static City FindTargetCity(Kingdom pKingdom, City pFrom)
        {
            try
            {
                List<City> cs = pKingdom.cities;
                if (cs == null) return null;

                City best = null;
                float bestDist = float.MaxValue;
                Vector2 from = pFrom.city_center;

                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c == pFrom || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive() || c.kingdom != pKingdom) continue; } catch { continue; }
                    if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue;

                    float d = Vector2.Distance(from, c.city_center);
                    if (d < bestDist) { bestDist = d; best = c; }
                }
                return best;
            }
            catch { return null; }
        }

        // ═══════════ 补给：王国每年拨 20 人一年的粮；缺粮/调不到 → 废弃据点 ═══════════

        /// <summary>
        /// 每年一次：
        ///   ① 把据点存粮补足到 FOOD_NEED（= 20 人 × 一年口粮 = 60），来源 = 本国其他城市的余粮；
        ///   ② 补完仍 &lt; FOOD_NEED（据点粮食不够 / 国家无法调拨下一年的粮食）→ 废弃据点：
        ///      军队撤回首都、居民迁回最近城市、拆建筑、移除城市。
        /// 返回 true = 已废弃（调用方跳过后续处理）。
        /// </summary>
        private static bool SupplyAndCheckFood(Kingdom pKingdom, City pCity, int pYear)
        {
            int since = 0;
            try { pCity.data.get(KeySince, out since, 0); } catch { }
            if (since <= 0)
            {
                // 建立当年：记下建立年份并免检（给 AI 一年时间建粮仓/居民定居）
                try { pCity.data.set(KeySince, pYear); } catch { }
                return false;
            }
            if (since >= pYear) return false;

            int have = 0;
            try { have = pCity.countFoodTotal(); } catch { }
            int deficit = FOOD_NEED - have;

            int moved = 0;
            if (deficit > 0)
            {
                // 据点没有仓储 → 兜底建粮仓（没空地就拆一栋非关键建筑腾格）；建仓期间给宽限，不计缺粮
                bool hasStorage = false;
                try { hasStorage = pCity.hasStorages(); } catch { }
                if (!hasStorage)
                {
                    hasStorage = EnsureStockpile(pCity);
                    if (!hasStorage)
                    {
                        int noStore = 0;
                        try { pCity.data.get(KeyNoStorage, out noStore, 0); } catch { }
                        noStore++;
                        try { pCity.data.set(KeyNoStorage, noStore); } catch { }
                        if (noStore <= MAX_NO_STORAGE_YEARS)
                        {
                            ExtLog.Info($"Stronghold: [{pCity.name}] 无粮仓 → 第 {noStore}/{MAX_NO_STORAGE_YEARS} 年建仓宽限（不计缺粮）");
                            return false;
                        }
                    }
                    else
                    {
                        try { pCity.data.set(KeyNoStorage, 0); } catch { }
                    }
                }

                moved = SupplyFood(pKingdom, pCity, deficit);
                try { have = pCity.countFoodTotal(); } catch { }
            }

            // ★ 2026-12-16 修复「据点几乎无法维持」——
            //   原逻辑：have < 60（≈5 年消耗；实测据点年耗 ~11）→ 立即废弃；
            //   新据点建城时存粮 0，国家其他城市余粮通常凑不满 60
            //   （日志：汜水/江陵 建城次年 存粮 0、调剂 0 → 直接废弃；只有恰逢首都有 60 余粮的庐州活下来）。
            //   新逻辑：
            //     ① 首次检查给「军屯起步粮」：不足 FOOD_INIT=30 的部分直接入库（国家调拨优先）；
            //     ② 每年尽量补到 60；补不满不立刻废 —— 存粮 ≥ FOOD_MIN=20 视为可维持；
            //     ③ 只有连续 FOOD_GRACE_YEARS=2 年 < 20 才废弃（给国家攒粮/调粮的宽限）。
            bool initGiven = false;
            try { pCity.data.get(KeyInitGiven, out initGiven, false); } catch { }
            if (!initGiven)
            {
                if (have < FOOD_INIT)
                {
                    int add = FOOD_INIT - have;
                    int added = AddMilitaryStartFood(pKingdom, pCity, add);
                    if (added > 0)
                    {
                        ExtLog.Info($"Stronghold: [{pCity.name}] 军屯起步粮 +{added}（存粮 {have} → {have + added}，保底 {FOOD_INIT}）");
                        try { have = pCity.countFoodTotal(); } catch { }
                        try { pCity.data.set(KeyInitGiven, true); } catch { }   // 成功入库才记已给（失败则下年重试）
                    }
                    else
                    {
                        ExtLog.Info($"Stronghold: [{pCity.name}] 军屯起步粮未能入库（无粮仓/无空位，已尝试拆建筑腾格；下年重试）");
                    }
                }
                else
                {
                    try { pCity.data.set(KeyInitGiven, true); } catch { }
                }
            }

            if (have >= FOOD_NEED)
            {
                try { pCity.data.set(KeyLowFood, 0); } catch { }
                if (moved > 0)
                {
                    FoodSupplied += moved;
                    ExtLog.Info($"Stronghold: [{pCity.name}] 王国拨粮 {moved}（据点存粮 {have - moved} → {have} / 需 {FOOD_NEED}＝{GARRISON_CAP} 人·年）");
                }
                return false;
            }

            if (have >= FOOD_MIN)
            {
                // 能维持（低于满储备 60，但 ≥ 最低口粮 20）→ 不废弃、缺粮年数清零
                try { pCity.data.set(KeyLowFood, 0); } catch { }
                ExtLog.Info($"Stronghold: [{pCity.name}] 存粮不足 {have}/{FOOD_NEED}（调剂 {moved}）→ 仍可维持（≥{FOOD_MIN}）");
                return false;
            }

            // < FOOD_MIN → 缺粮年 +1；连续 FOOD_GRACE_YEARS 年才废弃
            int lowCount = 0;
            try { pCity.data.get(KeyLowFood, out lowCount, 0); } catch { }
            lowCount++;
            try { pCity.data.set(KeyLowFood, lowCount); } catch { }

            if (lowCount < FOOD_GRACE_YEARS)
            {
                ExtLog.Info($"Stronghold: [{pCity.name}] 存粮告急 {have}/{FOOD_NEED}（调剂 {moved}）→ 缺粮第 {lowCount}/{FOOD_GRACE_YEARS} 年，暂不废弃");
                return false;
            }

            string why = $"连续 {lowCount} 年缺粮（存粮 {have}/{FOOD_NEED}，需补 {deficit}，只调到 {moved}）";
            ExtLog.Info($"Stronghold: [{pCity.name}] 粮食检查 {have}/{FOOD_NEED}（调剂 {moved}）→ 废弃据点（{why}）");
            AbandonedNoFood++;
            bool done = AbandonStronghold(pKingdom, pCity, why);
            return done;
        }

        /// <summary>
        /// 确保据点有可用粮仓：没有就建；城内没空地就拆一栋非关键建筑腾格再建。
        /// 2026-12-16：诊断出「新建据点无粮仓 → 起步粮 / 国家调粮 都进不去 → 连续 2 年 0 粮 → 废弃」（6 次）。
        /// </summary>
        private static bool EnsureStockpile(City pCity)
        {
            try
            {
                if (pCity == null || pCity.data == null) return false;
                bool has = false;
                try { has = pCity.hasStorages(); } catch { }
                if (has) return true;

                try { ZongFaZhiExt.States.NomadEconomy.TryEnsureStockpile(pCity); } catch { }
                try { has = pCity.hasStorages(); } catch { }
                try { CleanBrokenBuildings(pCity); } catch { }
                if (has) return true;

                // 没空地/建仓失败 → 拆一栋非关键建筑腾格（startDestroyBuilding；下年再建仓），再试一次
                if (FreeTileForStockpile(pCity))
                {
                    try { ZongFaZhiExt.States.NomadEconomy.TryEnsureStockpile(pCity); } catch { }
                    try { has = pCity.hasStorages(); } catch { }
                    try { CleanBrokenBuildings(pCity); } catch { }
                }
                return has;
            }
            catch { return false; }
        }

        /// <summary>拆一栋非关键（非粮仓/非中心；优先房屋/路，没有才拆农田等）建筑腾出可建格。返回是否拆了。</summary>
        private static bool FreeTileForStockpile(City pCity)
        {
            try
            {
                List<TileZone> zs = pCity.zones;
                if (zs == null) return false;
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int zi = 0; zi < zs.Count; zi++)
                    {
                        TileZone z = zs[zi];
                        if (z == null || z.tiles == null) continue;
                        for (int ti = 0; ti < z.tiles.Length; ti++)
                        {
                            WorldTile t = z.tiles[ti];
                            if (t == null || !t.hasBuilding()) continue;
                            Building b = t.building;
                            if (b == null || b.asset == null) continue;
                            string bid = b.asset.id ?? "";
                            if (bid == "type_stockpile" || bid == "stockpile") continue;
                            if (bid == "type_center" || bid == "center") continue;
                            if (pass == 0 && (bid == "type_farm" || bid == "type_windmill" || bid == "type_market" || bid == "farm")) continue;
                            // ★ 用原版正常拆除流程（startDestroyBuilding），不要直接 destroyObject：
                            //   destroyObject 会立刻把 data 置空，但城市列表/地块引用还在 → City.countFood 每帧 NRE。
                            try { b.startDestroyBuilding(); } catch { }
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        // ═══════════ 损坏建筑清理（2026-12-16）═══════════

        private static bool IsBrokenBuilding(Building b)
        {
            try { return b == null || b.data == null || b.asset == null; } catch { return true; }
        }

        private static void CleanBrokenBuildings()
        {
            try
            {
                if (World.world == null) return;

                // 1) 建筑管理器里的损坏建筑（BuildingZonesSystem.update / City.update 都会遍历到它们 → 每帧 NRE）
                int mgrRemoved = 0;
                try
                {
                    BuildingManager mgr = World.world.buildings;
                    if (mgr != null)
                    {
                        List<Building> all = null;
                        try { all = mgr.getSimpleList(); } catch { }
                        if (all != null)
                        {
                            for (int i = all.Count - 1; i >= 0; i--)
                            {
                                Building b = all[i];
                                if (!IsBrokenBuilding(b)) continue;
                                bool gone = false;
                                try { mgr.destroyObject(b); gone = true; } catch { }
                                if (!gone)
                                {
                                    try { mgr.removeObject(b); } catch { }
                                }
                                mgrRemoved++;
                            }
                        }
                    }
                }
                catch { }
                if (mgrRemoved > 0) ExtLog.Info($"Stronghold: 清理损坏建筑 {mgrRemoved} 个（建筑管理器：asset/data 为空半成品）");

                // 2) 各城列表 / zone 集合 / tile 引用
                if (World.world.cities == null) return;
                List<City> cs = World.world.cities.list;
                if (cs == null) return;
                for (int i = 0; i < cs.Count; i++) CleanBrokenBuildings(cs[i]);
            }
            catch { }
        }

        /// <summary>
        /// 清理某城里的「损坏建筑」（data/asset 为空的半成品，例如旧版 addBuilding("stockpile") 失败留下的）。
        /// 从 city.storages / city.buildings 列表、zone 集合与 tile.building 引用里一并摘掉，
        /// 避免 City.countFood / countBuildings 每帧 NRE。
        /// </summary>
        private static void CleanBrokenBuildings(City pCity)
        {
            try
            {
                if (pCity == null) return;
                int removed = 0;

                try { if (pCity.storages != null) removed += pCity.storages.RemoveAll(IsBrokenBuilding); } catch { }
                try { if (pCity.buildings != null) removed += pCity.buildings.RemoveAll(IsBrokenBuilding); } catch { }

                List<TileZone> zs = pCity.zones;
                if (zs != null)
                {
                    for (int zi = 0; zi < zs.Count; zi++)
                    {
                        TileZone z = zs[zi];
                        if (z == null || z.tiles == null) continue;
                        for (int ti = 0; ti < z.tiles.Length; ti++)
                        {
                            WorldTile t = z.tiles[ti];
                            if (t == null || t.building == null) continue;
                            Building b = t.building;
                            if (!IsBrokenBuilding(b)) continue;
                            try { z.buildings_all.Remove(b); } catch { }
                            try { z.buildings_render_list.Remove(b); } catch { }
                            try { z.removeBuildingMain(b); } catch { }
                            try { t.building = null; } catch { }
                            removed++;
                        }
                    }
                }
                if (removed > 0)
                {
                    ExtLog.Info($"Stronghold: 清理损坏建筑 {removed} 处（{pCity.name}：修粮仓失败留下的 asset/data 为空半成品）");
                }
            }
            catch { }
        }

        /// <summary>
        /// 军屯起步粮：从本国已有食物里取一种 id，直接入库（优先鱼/现有粮种）；返回实际入库数量。
        /// 仅在据点建立后的首次检查、存粮不足 FOOD_INIT 时调用（避免据点因「建城时 0 存粮」直接饿死）。
        /// </summary>
        private static int AddMilitaryStartFood(Kingdom pKingdom, City pCity, int pNeed)
        {
            if (pNeed <= 0) return 0;
            try
            {
                try { EnsureStockpile(pCity); } catch { }

                string fid = null;
                try
                {
                    List<City> cs = pKingdom != null ? pKingdom.cities : null;
                    ResType[] types = new ResType[] { ResType.Ingredient, ResType.Ingredient_Food, ResType.Food };
                    if (cs != null)
                    {
                        for (int ci = 0; ci < cs.Count && fid == null; ci++)
                        {
                            City src = cs[ci];
                            if (src == null || src.data == null) continue;
                            var slots = src.getTotalResourceSlots(types);
                            if (slots == null) continue;
                            foreach (CityStorageSlot s in slots)
                            {
                                if (s == null || string.IsNullOrEmpty(s.id) || s.amount <= 0) continue;
                                fid = s.id;
                                break;
                            }
                        }
                    }
                }
                catch { }
                if (string.IsNullOrEmpty(fid)) fid = "fish";

                int before = 0;
                try { before = pCity.countFoodTotal(); } catch { }
                try { pCity.addResourcesToRandomStockpile(fid, pNeed); } catch { }
                int after = 0;
                try { after = pCity.countFoodTotal(); } catch { }
                int got = after - before;
                if (got < 0) got = 0;
                return got;
            }
            catch { return 0; }
        }

        // ═══════════ 扩为城市（2026-12-16）：据点建立 > 10 年 → 尝试扩成普通城市 ═══════════

        /// <summary>
        /// 据点建立超过 UPGRADE_AGE_YEARS(10) 年后，每年尝试一次扩为城市（普通农耕城）：
        ///   ① 商业国家的据点不扩；
        ///   ② 周围相连无人占领空地 ≥ 据点本身大小（格数）；
        ///   ③ 粮食充足（存粮 ≥ UPGRADE_FOOD_MIN = 60）；
        ///   ④ 国库充足（可抽出 ≥ UPGRADE_GOLD_COST = 100 gold；扩张需拨款，从国库扣）。
        /// 满足 → 去「据点」后缀、转普通农耕城（面积/人口/驻军/风车市场等限制随之解除，之后按正常规则重判商业/游牧）。
        /// 返回 true = 已扩城。
        /// </summary>
        private static bool TryUpgradeToCity(Kingdom pKingdom, City pCity, int pYear)
        {
            try
            {
                int since = 0;
                try { pCity.data.get(KeySince, out since, 0); } catch { }
                if (since <= 0) return false;

                int age = pYear - since;
                if (age <= UPGRADE_AGE_YEARS) return false;

                // ① 国家性质（2026-12-16 晚）：商业国的据点也解禁升级，但升级结果 = 殖民地（见下方）
                StateKind kk = StateKindSystem.GetKind(pKingdom);
                bool isComm = (kk == StateKind.Commercial);

                // ② 相连无人占领空地 ≥ 据点本身大小
                int ownArea = StrongholdAreaTiles(pCity);
                if (ownArea <= 0) return false;
                int freeArea = ConnectedFreeLandTiles(pCity, ownArea);

                // ③ 粮食充足
                int food = 0;
                try { food = pCity.countFoodTotal(); } catch { }

                // ④ 国库/粮食充足（可抽出的 gold + 最多 90% 用余粮抵；扩张要拨款。2026-12-18：粮抵）
                int avail = 0;
                try { avail = MoneyDiplomacySystem.GoldAvailable(pKingdom, UPGRADE_GOLD_KEEP_PER_CITY); } catch { }
                int foodAvail = 0;
                try { foodAvail = MoneyDiplomacySystem.FoodCreditForFull(pKingdom, UPGRADE_GOLD_COST); } catch { foodAvail = 0; }

                bool firstTry = (age == UPGRADE_AGE_YEARS + 1);
                if (freeArea < ownArea)
                {
                    if (firstTry)
                        ExtLog.Info($"Stronghold: [{pCity.name}] 满 {UPGRADE_AGE_YEARS} 年，尝试扩城未成：相连空地 {freeArea} < 据点 {ownArea} 格（存粮 {food}/{UPGRADE_FOOD_MIN}，国库可拨 {avail}）");
                    return false;
                }
                if (food < UPGRADE_FOOD_MIN)
                {
                    if (firstTry)
                        ExtLog.Info($"Stronghold: [{pCity.name}] 满 {UPGRADE_AGE_YEARS} 年，尝试扩城未成：存粮 {food} < {UPGRADE_FOOD_MIN}（空地 {freeArea} ≥ 据点 {ownArea}）");
                    return false;
                }
                if (avail + foodAvail < UPGRADE_GOLD_COST)
                {
                    if (firstTry)
                        ExtLog.Info($"Stronghold: [{pCity.name}] 满 {UPGRADE_AGE_YEARS} 年，尝试扩城未成：国库可拨 {avail} + 粮抵最多 {foodAvail} < {UPGRADE_GOLD_COST} gold（空地 {freeArea} ≥ 据点 {ownArea}，存粮 {food}）");
                    return false;
                }

                // 2026-12-18：扩城拨款 = 粮最多抵 90%（foodAvail ≤ 54；1 粮=1 gold）+ 其余 gold（从国库/城金抽，每城留 5）
                int foodUse = 0;
                int goldNeed = UPGRADE_GOLD_COST;
                int paid = 0;
                try
                {
                    foodUse = Math.Min(foodAvail, UPGRADE_GOLD_COST);
                    goldNeed = UPGRADE_GOLD_COST - foodUse;
                    paid = MoneyDiplomacySystem.TakeGold(pKingdom, goldNeed, UPGRADE_GOLD_KEEP_PER_CITY);
                }
                catch { paid = 0; }
                if (paid < goldNeed)
                {
                    if (firstTry)
                        ExtLog.Info($"Stronghold: [{pCity.name}] 满 {UPGRADE_AGE_YEARS} 年，尝试扩城未成：拨款失败（需 {goldNeed} gold（粮抵 {foodUse}），只抽到 {paid}）");
                    return false;
                }
                int foodTaken = 0;
                try { foodTaken = MoneyDiplomacySystem.TakeGrain(pKingdom, foodUse); } catch { foodTaken = 0; }
                int totalPaid = paid + foodTaken;
                if (totalPaid < UPGRADE_GOLD_COST)
                {
                    // 粮没扣够（极端：余粮被同帧用掉）→ 用 gold 补
                    int extra = 0;
                    try { extra = MoneyDiplomacySystem.TakeGold(pKingdom, UPGRADE_GOLD_COST - totalPaid, UPGRADE_GOLD_KEEP_PER_CITY); } catch { }
                    paid += extra;
                    totalPaid += extra;
                }
                if (totalPaid < UPGRADE_GOLD_COST)
                {
                    if (firstTry)
                        ExtLog.Info($"Stronghold: [{pCity.name}] 满 {UPGRADE_AGE_YEARS} 年，尝试扩城未成：拨款失败（需 {UPGRADE_GOLD_COST}，金 {paid} + 粮抵 {foodTaken} = {totalPaid}）");
                    return false;
                }

                // 2026-12-16 晚：去「据点」后缀 + 清据点标志（两种升级结果都要先做）
                string oldName = pCity.name;
                StripNameSuffix(pCity);
                try { pCity.data.set(KeyInitGiven, false); } catch { }
                try { pCity.data.set(KeyLowFood, 0); } catch { }

                if (isComm)
                {
                    // 商业国据点升级 → 殖民地（独立国，与宗主结盟、纳贡；复用 ColonySystem.CreateColony）
                    try { pCity.data.set(KeySince, 0); } catch { }
                    City home = null;
                    try { home = pKingdom.capital; } catch { }
                    Kingdom nk = null;
                    try { nk = ColonySystem.CreateColony(pKingdom, pCity, home, false); } catch (Exception ex) { ExtLog.Warn("Stronghold: 据点升级殖民地异常: " + ex.Message); }
                    if (nk == null)
                    {
                        ExtLog.Warn($"Stronghold: [{pCity.name}] 据点建立 {age} 年 → 升级殖民地失败（转为普通农耕城兜底）");
                        StateKindSystem.ForceCityKind(pCity, StateKind.Agrarian);
                        UpgradedToCity++;
                        return false;
                    }
                    UpgradedToCity++;
                    try { ZongFaZhiExt.Chronicle.Ext1Chronicle.StrongholdUpgraded(pKingdom, oldName, pCity, true, nk.name); } catch { }
                    ExtLog.Info($"Stronghold: [{pCity.name}] 据点建立 {age} 年 → 升级为殖民地 [{nk.name}]（宗主 [{pKingdom.name}]；相连空地 {freeArea} ≥ 据点 {ownArea} 格；存粮 {food}/{UPGRADE_FOOD_MIN}；拨款 {paid} gold+粮抵 {foodTaken}； {paid} gold，国库余 {avail - paid}）");
                    return true;
                }

                // 非商业国：转普通农耕城（清据点标志；之后按正常城市运作）
                StateKindSystem.ForceCityKind(pCity, StateKind.Agrarian);
                UpgradedToCity++;
                try { ZongFaZhiExt.Chronicle.Ext1Chronicle.StrongholdUpgraded(pKingdom, oldName, pCity, false, null); } catch { }

                ExtLog.Info($"Stronghold: [{pCity.name}] 据点建立 {age} 年 → 扩展为城市（相连空地 {freeArea} ≥ 据点 {ownArea} 格；存粮 {food}/{UPGRADE_FOOD_MIN}；拨款 {paid} gold + 粮抵 {foodTaken}，国库余 {Math.Max(0, avail - paid)}）");
                return true;
            }
            catch { return false; }
        }

        /// <summary>据点本身大小（格数）：所有 zone 的 tile 数之和。</summary>
        private static int StrongholdAreaTiles(City pCity)
        {
            try
            {
                List<TileZone> zs = pCity.zones;
                if (zs == null) return 0;
                int n = 0;
                for (int i = 0; i < zs.Count; i++)
                {
                    TileZone z = zs[i];
                    if (z == null || z.tiles == null) continue;
                    n += z.tiles.Length;
                }
                return n;
            }
            catch { return 0; }
        }

        /// <summary>与据点领土相邻、连成一片的无人占领陆地格数（BFS，数到 pNeed 即停）。</summary>
        private static int ConnectedFreeLandTiles(City pCity, int pNeed)
        {
            try
            {
                WorldTile[,] tmap = World.world.tiles_map;
                if (tmap == null) return 0;
                int w = tmap.GetLength(0);
                int h = tmap.GetLength(1);
                List<TileZone> zs = pCity.zones;
                if (zs == null) return 0;

                HashSet<int> visited = new HashSet<int>();
                Queue<int> q = new Queue<int>();
                int[] dx = new int[] { 1, -1, 0, 0 };
                int[] dy = new int[] { 0, 0, 1, -1 };

                // 种子：据点每格的四邻中，属于「空地」的格子
                for (int zi = 0; zi < zs.Count; zi++)
                {
                    TileZone z = zs[zi];
                    if (z == null || z.tiles == null) continue;
                    for (int ti = 0; ti < z.tiles.Length; ti++)
                    {
                        WorldTile t = z.tiles[ti];
                        if (t == null) continue;
                        int tx = t.x;
                        int ty = t.y;
                        for (int d = 0; d < 4; d++)
                        {
                            int nx = tx + dx[d];
                            int ny = ty + dy[d];
                            if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                            WorldTile nb = tmap[nx, ny];
                            if (!IsFreeLand(nb)) continue;
                            int key = ny * w + nx;
                            if (visited.Contains(key)) continue;
                            visited.Add(key);
                            q.Enqueue(key);
                        }
                    }
                }

                int count = 0;
                while (q.Count > 0 && count < pNeed)
                {
                    int key = q.Dequeue();
                    count++;
                    int x = key % w;
                    int y = key / w;
                    for (int d = 0; d < 4; d++)
                    {
                        int nx = x + dx[d];
                        int ny = y + dy[d];
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                        WorldTile nb = tmap[nx, ny];
                        if (!IsFreeLand(nb)) continue;
                        int nk = ny * w + nx;
                        if (visited.Contains(nk)) continue;
                        visited.Add(nk);
                        q.Enqueue(nk);
                    }
                }
                return count;
            }
            catch { return 0; }
        }

        /// <summary>无人占领的空地：非水域、且不被任何城市占领（tile.zone.city == null）。</summary>
        private static bool IsFreeLand(WorldTile pTile)
        {
            if (pTile == null) return false;
            try
            {
                if (pTile.is_liquid) return false;
                TileZone z = pTile.zone;
                if (z != null && z.city != null) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>从本国其他城市（非据点）的余粮里凑 pNeed 单位搬到据点；返回实际搬到的数量。</summary>
        private static int SupplyFood(Kingdom pKingdom, City pTo, int pNeed)
        {
            int moved = 0;
            try
            {
                List<City> cs = pKingdom.cities;
                if (cs == null) return 0;

                ResType[] types = new ResType[]
                {
                    ResType.Ingredient, ResType.Ingredient_Food, ResType.Food
                };

                for (int ci = 0; ci < cs.Count && moved < pNeed; ci++)
                {
                    City src = cs[ci];
                    if (src == null || src == pTo || src.data == null) continue;
                    try { if (src.isRekt() || !src.isAlive() || src.kingdom != pKingdom) continue; } catch { continue; }
                    if (StateKindSystem.GetCityKind(src) == StateKind.Stronghold) continue;

                    var slots = src.getTotalResourceSlots(types);
                    if (slots == null) continue;

                    List<string> ids = new List<string>();
                    List<int> amounts = new List<int>();
                    foreach (CityStorageSlot s in slots)
                    {
                        if (s == null) continue;
                        if (string.IsNullOrEmpty(s.id) || s.amount <= 0) continue;
                        if (ids.Contains(s.id)) continue;
                        ids.Add(s.id);
                        amounts.Add(s.amount);
                    }

                    for (int i = 0; i < ids.Count && moved < pNeed; i++)
                    {
                        int avail = amounts[i] - FOOD_DONOR_RESERVE;
                        if (avail <= 0) continue;
                        int take = Math.Min(avail, pNeed - moved);
                        if (take <= 0) continue;
                        int got = CommercialStateSystem.MoveResource(src, pTo, ids[i], take);
                        if (got > 0) moved += got;
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Stronghold.SupplyFood: " + e.Message);
            }
            return moved;
        }

        /// <summary>废弃据点：军队撤回首都、居民迁回最近城市、拆建筑、移除城市。</summary>
    private static bool AbandonStronghold(Kingdom pKingdom, City pCity, string pWhy)
    {
        try
        {
            // 本国仍有普通城，只结算这座即将废弃的据点，不提前动王国国库。
            if (pCity != null && pCity.data != null) ZongFaZhiExt.Economy.FiscalContinuitySystem.PreSettleCityBeforeExternalCleanup(pCity);
            City target = FindTargetCity(pKingdom, pCity);
                if (target == null)
                {
                    ExtLog.Info($"Stronghold: [{pCity.name}] 需要废弃，但本国没有其他城市可撤 → 暂不废弃");
                    return false;
                }

                City armyTarget = null;
                try { armyTarget = pKingdom.capital; } catch { }
                if (armyTarget == null || armyTarget == pCity || armyTarget.kingdom != pKingdom) armyTarget = target;

                // 1) 单位撤离：军队 → 首都；居民 → 最近城市
                List<Actor> units = new List<Actor>();
                try
                {
                    foreach (Actor a in pCity.getUnits())
                    {
                        if (a != null) units.Add(a);
                    }
                }
                catch { }

                int army = 0, civ = 0;
                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    try
                    {
                        if (a == null || a.asset == null) continue;
                        if (a.asset.is_boat) continue;
                        if (!a.isAlive()) continue;

                        bool isWar = a.isWarrior();
                        City dest = isWar ? armyTarget : target;
                        a.joinCity(dest);
                        if (isWar) army++; else civ++;
                    }
                    catch { }
                }

                // 2) 拆建筑（同游牧弃城：走原版 startDestroyBuilding）
                int demolished = 0;
                try
                {
                    List<TileZone> zones = pCity.zones;
                    if (zones != null)
                    {
                        for (int zi = 0; zi < zones.Count; zi++)
                        {
                            TileZone z = zones[zi];
                            if (z == null || z.tiles == null) continue;
                            WorldTile[] tiles = z.tiles;
                            for (int ti = 0; ti < tiles.Length; ti++)
                            {
                                WorldTile t = tiles[ti];
                                if (t == null || !t.hasBuilding()) continue;
                                try
                                {
                                    t.building.startDestroyBuilding();
                                    demolished++;
                                }
                                catch { }
                            }
                        }
                    }
                }
                catch { }

                // 3) 牲畜迁移（若有）
                try { ZongFaZhiExt.States.LivestockSystem.MigrateFromCity(pCity, target); } catch { }

                string cname = pCity.name;
                string armyName = armyTarget.name;
                string civName = target.name;

                // 4) 移除城市（原版唯一入口）
                // 2026-12-24：下面 StrongholdAbandoned 已有专门史笔，先打凭证防 removeObject 兜底钩子重复写。
            try { ZongFaZhiExt.Chronicle.CityPerishedChronicle.MarkRecorded(pCity); } catch { }
            World.world.cities.removeObject(pCity);
            RefreshSmoothCityBordersAfterRemoval();

            Abandoned++;
                ExtLog.Info($"Stronghold: [{cname}] 废弃（{pWhy}）→ 军队 {army} 撤回 [{armyName}]，居民 {civ} 迁回 [{civName}]，拆建筑 {demolished}");

                // 史官：弃据点
                try { ZongFaZhiExt.Chronicle.Ext1Chronicle.StrongholdAbandoned(pKingdom, pCity, pWhy); } catch { }
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Warn("Stronghold.AbandonStronghold: " + e.Message);
                return false;
            }
        }

        private static void Diag(Kingdom pKingdom, City pCity)
        {
            try
            {
                int zones = 0;
                try { zones = pCity.countZones(); } catch { }

                float maxD = 0f;
                TileZone center = CenterZone(pCity);
                if (center != null)
                {
                    List<TileZone> zs = pCity.zones;
                    if (zs != null)
                    {
                        for (int i = 0; i < zs.Count; i++)
                        {
                            TileZone z = zs[i];
                            if (z == null) continue;
                            int dx = z.x - center.x;
                            int dy = z.y - center.y;
                            float d2 = dx * dx + dy * dy;
                            if (d2 > maxD) maxD = d2;
                        }
                    }
                }

                int pop = 0;
                try { pop = pCity.getPopulationPeople(); } catch { }
                int war = 0;
                try { war = pCity.countWarriors(); } catch { }
                int residents = pop - war;
                int food = 0;
                try { food = pCity.countFoodTotal(); } catch { }
                int lowYears = 0;
                try { pCity.data.get(KeyLowFood, out lowYears, 0); } catch { }

                int age = 0;
                try { int sy = 0; pCity.data.get(KeySince, out sy, 0); if (sy > 0) age = Date.getCurrentYear() - sy; } catch { }
                ExtLog.Info($"StrongholdDiag: [{pCity.name}] zones={zones} 最远={Math.Sqrt(maxD):0.0} 格（上限半径 {ZONE_CAP_RADIUS}）" +
                            $" 居民 {residents}/{POP_MAX} 驻军 {war}/{GARRISON_CAP} 存粮 {food}/{FOOD_NEED} 建 {age} 年" +
                            (lowYears > 0 ? $"（缺粮第 {lowYears} 年）" : ""));
            }
            catch { }
        }
    }
}
