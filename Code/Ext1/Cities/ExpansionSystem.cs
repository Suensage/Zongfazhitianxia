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
    /// 需求22 追加（2026-12-15）：王国扩张加速 + 据点不再堵死扩张。
    ///
    /// ═══ 原版机制（IL 核实）═══
    ///   · 国王扩张建城是一个「决策」：`DecisionsLibrary.initDecisionsKings` 里注册
    ///     `king_check_new_city_foundation`（priority=Layer_2_Moderate，cooldown=60 秒，weight=3，
    ///     unique，only_adult；action_check_launch 另查条件）。
    ///   · `UtilityBasedDecisionSystem.registerDecisionArrayGameplay` → `Actor.isDecisionOnCooldown(idx, asset.cooldown)`
    ///     → 冷却内不参与；`Actor.setDecisionCooldown(asset)` 在触发后写 `curWorldTime + cooldown`。
    ///     → 所以**扩张速度 = 1/cooldown**：60 秒 → 40 秒 = 扩张速度 +50%。
    ///   · `BehKingCheckNewCityFoundation.hasCitiesWithoutPopulation`：任一城 `countUnits() <= 30`
    ///     且可达首都 → 返回 true → **本次不扩张**。
    ///     ⚠️ 据点人口上限 10（+驻军 20 最多 30）→ 永远 ≤30 → **据点会让该国永久不再扩张**！
    ///   · `getCityListForExpansion`：源城须 `population_adults >= 30 && !needSettlers()`；据点虽通常不满足，
    ///     但驻军满员时可能 adults≥30 → 把据点从扩张源里剔除。
    ///
    /// ═══ 我们的改动 ═══
    ///   ① 决策 `king_check_new_city_foundation` 冷却 60 → 40 秒（扩张速度 ×1.5）
    ///   ② `hasCitiesWithoutPopulation` prefix：重写判定，**跳过据点**（据点不算「人口不足的城」）
    ///   ③ `getCityListForExpansion` postfix：从扩张源列表里**删掉据点**
    ///
    /// 安装时机：`DecisionsLibrary.init` postfix + 装好时立刻改一次（资产库可能早已初始化）。
    /// </summary>
    internal static class ExpansionSystem
    {
        public static bool Enabled = true;

        /// <summary>原版扩大扩张决策冷却（秒）。</summary>
        public const int ORIGINAL_COOLDOWN = 60;
        /// <summary>新冷却（秒）：60 / 1.5 = 40 → 扩张决策发射频率 +50%。</summary>
        public const int NEW_COOLDOWN = 40;
        /// <summary>扩张速度倍率。</summary>
        public const float SPEED_MULT = 1.5f;
        /// <summary>原版「人口不足」阈值（任一城 ≤ 此值则不扩张）。</summary>
        public const int UNDER_POP_THRESHOLD = 30;

        public const string DECISION_ID = "king_check_new_city_foundation";

        // ── 据点最小陆地减半（2026-12-16 晚，用户定）──
        //   原版建城最小陆地（CityPlaceFinder.prepareBasicZones / TileZone.canStartCityHere）：
        //     ① 所在岛屿陆地 ≥ 300 格；② 所选 zone 陆地 ≥ 64 格且无丘陵。
        //   王国扩张建新城现在 100% 是据点（StrongholdSystem.FOUND_CHANCE=1）→ 据点把两个门槛都减半：
        //     岛 ≥ 150 格、zone ≥ 32 格 → 可以在更小的地方建据点。
        //   新国家首城（BehCheckBuildCity，_inExpansion=false）仍按原版 300 / 64，不放开。
        public const int ORIGINAL_MIN_ISLAND_TILES = 300;
        public const int STRONGHOLD_MIN_ISLAND_TILES = 150;
        public const int ORIGINAL_MIN_ZONE_GROUND_TILES = 64;
        public const int STRONGHOLD_MIN_ZONE_GROUND_TILES = 32;

        /// <summary>当前是否正处在「王国扩张建新城」行为里（BehKingCheckNewCityFoundation.execute 期间）。</summary>
        private static bool _inExpansion;

        private static bool _patched;
        private static bool _decisionApplied;
        private static int _appliedCount;

        public static int Applied;
        /// <summary>因「凑不出据点扩张钱」被拦下的扩张次数（2026-12-16 晚）。</summary>
        public static int PoorBlocked;

        public static void Reset()
        {
            Applied = 0;
            PoorBlocked = 0;
        }

        public static string Stat()
        {
            return $"扩张决策冷却 60→{NEW_COOLDOWN} 秒（×{SPEED_MULT:0.0}，已应用 {Applied} 次）；据点不堵扩张、不作扩张源；穷国不建据点（拦 {PoorBlocked} 次）";
        }

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ④ 王国扩张建据点：最小陆地减半（2026-12-16 晚）
            //   · 原想挂 BehKingCheckNewCityFoundation.execute，但该法挂载报 `IL Compile Error`（Harmony 编不了），
            //     改在 execute 的第一个调用 hasCitiesWithoutPopulation 前缀里置 _inExpansion + 强制 city_place_finder 重算
            //     → CityPlaceFinder.prepareBasicZones 用 150/32；其余场景（首城）仍 300/64。
            //   · flag 在 getCityListForExpansion postfix（ExpansionListPostfix）与 BehCheckBuildCity 前缀里清。

            try
            {
                MethodInfo m = typeof(CityPlaceFinder).GetMethod("prepareBasicZones",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(ExpansionSystem), nameof(PrepareBasicZonesPrefix)));
                    ExtLog.Info("Expansion: 已挂 CityPlaceFinder.prepareBasicZones（扩张建据点：最小陆地减半）");
                }
                else ExtLog.Warn("Expansion: 未找到 CityPlaceFinder.prepareBasicZones");
            }
            catch (Exception e) { ExtLog.Warn("Expansion: prepareBasicZones 挂载失败 " + e.Message); }

            // ⑤ 首城路径（BehCheckBuildCity）不享受减半：进 execute 前清 flag + 用原版 300/64 重算
            try
            {
                Type t = FarmSystemFindType("BehCheckBuildCity");
                MethodInfo m = t != null ? t.GetMethod("execute",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(ExpansionSystem), nameof(FirstCityExecutePrefix)));
                    ExtLog.Info("Expansion: 已挂 BehCheckBuildCity.execute（首城建城仍用原版 300/64 最小陆地）");
                }
                else ExtLog.Warn("Expansion: 未找到 BehCheckBuildCity.execute");
            }
            catch (Exception e) { ExtLog.Warn("Expansion: BehCheckBuildCity 挂载失败 " + e.Message); }

            // ① 决策冷却：DecisionsLibrary.init 之后改
            try
            {
                Type t = FarmSystemFindType("DecisionsLibrary");
                MethodInfo m = t != null ? t.GetMethod("init",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(ExpansionSystem), nameof(InitPostfix)));
                    ExtLog.Info("Expansion: 已挂 DecisionsLibrary.init（修改王国扩张决策冷却）");
                }
                else ExtLog.Warn("Expansion: 未找到 DecisionsLibrary.init");
            }
            catch (Exception e) { ExtLog.Warn("Expansion: DecisionsLibrary.init 挂载失败 " + e.Message); }

            // 资产库可能早已初始化 → 立刻应用一次
            ApplyDecision(null);

            // ② 据点不堵扩张：hasCitiesWithoutPopulation（跳过据点）
            try
            {
                Type t = ZongFaZhiExt.Farms.FarmSystem.FindGameType("BehKingCheckNewCityFoundation");
                MethodInfo m = t != null ? t.GetMethod("hasCitiesWithoutPopulation",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(ExpansionSystem), nameof(NoPopPrefix)));
                    ExtLog.Info("Expansion: 已挂 BehKingCheckNewCityFoundation.hasCitiesWithoutPopulation（据点不算人口不足的城）");
                }
                else ExtLog.Warn("Expansion: 未找到 hasCitiesWithoutPopulation");
            }
            catch (Exception e) { ExtLog.Warn("Expansion: hasCitiesWithoutPopulation 挂载失败 " + e.Message); }

            // ③ 据点不作扩张源：getCityListForExpansion postfix
            try
            {
                Type t = ZongFaZhiExt.Farms.FarmSystem.FindGameType("BehKingCheckNewCityFoundation");
                MethodInfo m = t != null ? t.GetMethod("getCityListForExpansion",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(ExpansionSystem), nameof(ExpansionListPostfix)));
                    ExtLog.Info("Expansion: 已挂 BehKingCheckNewCityFoundation.getCityListForExpansion（据点不作扩张源）");
                }
                else ExtLog.Warn("Expansion: 未找到 getCityListForExpansion");
            }
            catch (Exception e) { ExtLog.Warn("Expansion: getCityListForExpansion 挂载失败 " + e.Message); }

            _patched = true;
        }

        private static Type FarmSystemFindType(string pName)
        {
            try { return ZongFaZhiExt.Farms.FarmSystem.FindGameType(pName); }
            catch { return null; }
        }

        // ═══════════ ① 决策冷却 ═══════════

        private static void InitPostfix(DecisionsLibrary __instance)
        {
            ApplyDecision(__instance);
        }

        private static void ApplyDecision(DecisionsLibrary pLib)
        {
            try
            {
                DecisionsLibrary lib = pLib;
                if (lib == null)
                {
                    try { lib = AssetManager.decisions_library; } catch { }
                }
                if (lib == null) { ExtLog.Warn("Expansion: decisions_library 未就绪，等 init 后再应用"); return; }

                DecisionAsset a = null;
                try { a = lib.get(DECISION_ID); } catch { }
                if (a == null) { ExtLog.Warn("Expansion: 未找到决策 " + DECISION_ID); return; }

                if (a.cooldown == NEW_COOLDOWN && _decisionApplied) return;

                int old = a.cooldown;
                a.cooldown = NEW_COOLDOWN;
                _decisionApplied = true;
                Applied++;

                ExtLog.Info($"Expansion: 王国扩张决策 [{DECISION_ID}] 冷却 {old} → {NEW_COOLDOWN} 秒（扩张速度 ×{SPEED_MULT:0.0}：{1f / Math.Max(1, old):0.000} → {1f / NEW_COOLDOWN:0.000} 次/秒；weight={a.weight:0.0}）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("Expansion: 修改扩张决策冷却失败 " + e.Message);
            }
        }

        // ═══════════ ② 据点不算「人口不足的城」 ═══════════

        /// <summary>
        /// 原版：任一城 countUnits() ≤ 30 且可达首都 → true → 不扩张。
        /// 我们：据点（人口上限 10，+驻军最多 30）不算 → 否则一旦建了据点，该国就永久不能扩张了。
        /// 没有据点 → 直接放行原版逻辑。
        /// </summary>
        private static bool NoPopPrefix(Kingdom __0, ref bool __result)
        {
            try
            {
                if (!Enabled || __0 == null) return true;

                // 2026-12-16 晚：进入王国扩张决策 → 置 _inExpansion 并强制 city_place_finder 重算（准备 150/32 阈值）
                _inExpansion = true;
                try { World.world.city_zone_helper.city_place_finder.setDirty(); } catch { }

                if (StateKindSystem.CountStrongholds(__0) <= 0) return true;   // 无据点 → 走原版

                WorldTile capTile = null;
                try
                {
                    City cap = __0.capital;
                    if (cap != null) capTile = cap.getTile(false);
                }
                catch { }
                if (capTile == null) { __result = false; return false; }

                bool hit = false;
                try
                {
                    foreach (City c in __0.getCities())
                    {
                        if (c == null || c.data == null) continue;
                        if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue;   // ★ 据点不算

                        try
                        {
                            if (c.countUnits() <= UNDER_POP_THRESHOLD)
                            {
                                WorldTile t = c.getTile(false);
                                if (t != null && t.reachableFrom(capTile)) { hit = true; break; }
                            }
                        }
                        catch { }
                    }
                }
                catch { }

                __result = hit;
                return false;
            }
            catch { return true; }
        }

        // ═══════════ ④ 扩张建据点：最小陆地减半（2026-12-16 晚）═══════════

        /// <summary>首城建城（BehCheckBuildCity）前缀：退出扩张语义 + 强制用原版 300/64 重算，避免沿用扩张时的 150/32 缓存。</summary>
        private static bool FirstCityExecutePrefix()
        {
            try
            {
                _inExpansion = false;
                try { World.world.city_zone_helper.city_place_finder.setDirty(); } catch { }
            }
            catch { }
            return true;
        }

        /// <summary>
        /// 替代原版 CityPlaceFinder.prepareBasicZones：原版只把「岛屿 ≥300 且 canStartCityHere（zone 陆地 ≥64 且无丘陵）」的 zone 标为可建城。
        /// 扩张建据点（_inExpansion）时改用「岛屿 ≥150 且 zone 陆地 ≥32 且无丘陵」；其它情况（首城）照原版 300/64。
        /// </summary>
        private static bool PrepareBasicZonesPrefix()
        {
            try
            {
                List<TileZone> zones = null;
                try { zones = World.world.zone_calculator.zones; } catch { }
                if (zones == null) return true;

                bool ex = _inExpansion;
                int minIsland = ex ? STRONGHOLD_MIN_ISLAND_TILES : ORIGINAL_MIN_ISLAND_TILES;

                for (int i = 0; i < zones.Count; i++)
                {
                    TileZone z = zones[i];
                    if (z == null) continue;

                    bool ok;
                    if (!ex)
                    {
                        try { ok = z.canStartCityHere(); } catch { ok = false; }
                    }
                    else
                    {
                        try
                        {
                            ok = !z.hasCity() && z.tiles_with_ground >= STRONGHOLD_MIN_ZONE_GROUND_TILES
                                 && !z.hasTilesOfType(TileLibrary.hills);
                        }
                        catch { ok = false; }
                    }

                    if (ok)
                    {
                        try
                        {
                            if (z.centerTile == null || z.centerTile.region == null || z.centerTile.region.island == null
                                || z.centerTile.region.island.getTileCount() < minIsland)
                                ok = false;
                        }
                        catch { ok = false; }
                    }

                    if (!ok)
                    {
                        try { z.setGoodForNewCity(false); } catch { }
                    }
                }
                return false;   // 已完整替代原方法
            }
            catch { return true; }
        }

        // ═══════════ ③ 据点不作扩张源 ═══════════

        private static void ExpansionListPostfix(Kingdom __0, ref ListPool<City> __result)
        {
            try
            {
                _inExpansion = false;   // recalc 已按 150/32 算完 → 退出扩张语义
                if (__result == null || __result.Count == 0) return;
                __result.RemoveAll(delegate (City c)
                {
                    if (c == null || c.data == null) return true;
                    return StateKindSystem.GetCityKind(c) == StateKind.Stronghold;
                });
                if (__result.Count == 0) return;

                // 2026-12-16 晚（用户定）：凑不出「据点扩张为城市」那笔钱（UPGRADE_GOLD_COST=60 gold，
                //   每城留 UPGRADE_GOLD_KEEP_PER_CITY=5）的穷国 → 不建据点（本次不扩张）。
                //   与 TryUpgradeToCity 的国库判定同口径，避免穷国扩张出一堆永远升不了的据点。
                if (__0 == null) return;
                int avail = 0;
                bool ok = false;
                try { avail = MoneyDiplomacySystem.GoldAvailable(__0, StrongholdSystem.UPGRADE_GOLD_KEEP_PER_CITY); ok = true; } catch { }
                // 2026-12-18：据点扩张钱也支持「粮最多抵 90%」（与 TryUpgradeToCity 同口径；粮抵后仍需 ≥10% gold）
                int foodAvail = 0;
                try { foodAvail = MoneyDiplomacySystem.FoodCreditForFull(__0, StrongholdSystem.UPGRADE_GOLD_COST); } catch { foodAvail = 0; }
                if (ok && avail + foodAvail < StrongholdSystem.UPGRADE_GOLD_COST)
                {
                    __result.Clear();
                    PoorBlocked++;
                    if (PoorBlocked <= 5 || (PoorBlocked % 20) == 0)
                        ExtLog.Info($"Expansion: [{__0.name}] 国库可拨 {avail} + 粮抵最多 {foodAvail} < {StrongholdSystem.UPGRADE_GOLD_COST} gold（据点扩张钱；粮抵≤100%）→ 穷国不建据点，本次不扩张（累计 {PoorBlocked} 次）");
                }
            }
            catch { }
        }
    }
}
