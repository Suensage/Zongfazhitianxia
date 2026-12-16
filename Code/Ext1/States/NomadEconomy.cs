using System;
using System.Collections.Generic;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 游牧经济（需求15 / 第二批）：食物来源。
    ///
    /// ═══ 原版食物从哪来 ═══
    ///
    ///   City.getTotalFood() → _current_total_food
    ///     ← City.updateTotalFood() ← countFoodTotal() ← countFood()
    ///     ← city.storages 里每个仓储建筑的 Building.countFood()
    ///
    /// 也就是说：**粮仓里的食物资源 = 城市食物**。
    /// 游牧不种田，就没有麦子进仓 → 必须另找食物。
    ///
    /// ═══ 本模块做法 ═══
    ///
    /// 用「畜牧产出」直接往粮仓里加肉（真实资源，能被吃、能显示）：
    ///
    ///   目标存粮 = 人口 × FOOD_TARGET_PER_POP
    ///   每 5 秒检查一次，存粮不足就补一次（每次最多补 人口 份）
    ///
    /// 因为补的是**真实资源**（`City.addResourcesToRandomStockpile`），
    /// 原版的吃饭、消耗、UI、迁徙判定全都自动成立，不需要改任何原版逻辑。
    ///
    /// B4 掠夺：国家处于战争状态时，目标存粮 × WAR_LOOT_MULTIPLIER
    /// （游牧靠打仗抢粮，战时会更宽裕；和平期只能靠自己的畜牧）。
    ///
    /// 食物种类：取该城亚种「食谱」里允许的食物，优先 meat。
    /// （不同亚种食谱不同，乱塞可能吃不了）
    /// ═══
    /// </summary>
    internal static class NomadEconomy
    {
        public static bool Enabled = true;

        /// <summary>目标存粮 = 人口 × 此值。</summary>
        public const float FOOD_TARGET_PER_POP = 3f;
        /// <summary>
        /// 2026-12-16 用户定：游牧「畜牧口粮」与畜群规模挂钩 —— 每头牲畜对应 10 meat 的存粮目标
        /// （≈ 3.3 人·年 口粮，按实测 30 人年耗 ~11 粮）；没有牲畜就不补肉。战时掠夺不受此限。
        /// </summary>
        public const int HERD_FOOD_PER_HEAD = 10;

        /// <summary>战时掠夺加成：目标存粮 × 此值。</summary>
        public const float WAR_LOOT_MULTIPLIER = 1.5f;

        /// <summary>检查间隔（秒）。</summary>
        private const float TICK_INTERVAL = 5f;

        /// <summary>优先选择的肉食资源，按顺序尝试。</summary>
        private static readonly string[] FoodPreference =
        {
            "meat", "fish", "berries", "wheat", "bread", "mushrooms",
            "bananas", "coconut", "desert_berries", "pine_cones",
            "candy", "honey", "lemons", "peppers", "herbs"
        };

        // ── 状态 ──
        private static float _nextTick;
        private static int _worldSeed = int.MinValue;
        private static readonly HashSet<long> _logged = new HashSet<long>();

        // ── 统计 ──
        public static int Ticks, CitiesFed, TotalAdded, NoStockpile;

        public static void Reset()
        {
            _nextTick = 0f;
            _worldSeed = int.MinValue;
            _logged.Clear();
            Ticks = CitiesFed = TotalAdded = NoStockpile = 0;
        }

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
                    _logged.Clear();
                }

                float now = Time.realtimeSinceStartup;
                if (now < _nextTick) return;
                _nextTick = now + TICK_INTERVAL;
                Ticks++;

                List<Kingdom> list = World.world.kingdoms.list;
                if (list == null) return;

                for (int i = 0; i < list.Count; i++)
                {
                    Kingdom k = list[i];
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt()) continue; } catch { }

                    if (!StateKindSystem.IsNomadicLike(k)) continue;

                    bool atWar = false;
                    try { atWar = k.hasEnemies(); } catch { }

                    List<City> cities = k.cities;
                    if (cities == null) continue;

                    for (int ci = 0; ci < cities.Count; ci++)
                    {
                        City c = cities[ci];
                        if (c == null || c.data == null) continue;
                        try { if (c.isRekt()) continue; } catch { }

                        FeedCity(k, c, atWar);
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("NomadEconomy.Tick: " + e.Message);
            }
        }

        private static void FeedCity(Kingdom pKingdom, City pCity, bool pAtWar)
        {
            try
            {
                int pop = 0;
                try { pop = pCity.getPopulationPeople(); } catch { }
                if (pop <= 0) return;

                float mult = pAtWar ? WAR_LOOT_MULTIPLIER : 1f;
                int target = Mathf.Max(1, Mathf.FloorToInt(pop * FOOD_TARGET_PER_POP * mult));

                // 2026-12-16 用户定：非战时，畜牧口粮上限 = 牲畜头数 × HERD_FOOD_PER_HEAD；
                //   没有牲畜就补不进肉（战时掠夺不受此限——抢来的肉不是自己养的）。
                int herd = 0;
                try { herd = LivestockSystem.CountLivestockForCity(pCity); } catch { }
                if (!pAtWar)
                {
                    int herdCap = herd * HERD_FOOD_PER_HEAD;
                    if (target > herdCap) target = herdCap;
                }
                if (target <= 0) return;

                int current = 0;
                try { current = pCity.countFoodTotal(); } catch { }

                int need = target - current;
                if (need <= 0) return;

                string food = PickFood(pCity);
                if (string.IsNullOrEmpty(food)) return;

                int chunk = Mathf.Max(1, pop);
                int add = Mathf.Min(need, chunk);

                int added = 0;
                try { added = pCity.addResourcesToRandomStockpile(food, add); } catch { }

                if (added > 0)
                {
                    CitiesFed++;
                    TotalAdded += added;
                    LogOnce(pCity, pop, current, target, added, food, pAtWar, herd);
                }
                else
                {
                    // 没有仓储建筑 / 粮仓放不下 → 兜底：自动补建一个粮仓
                    NoStockpile++;

                    bool hasStorage = false;
                    try { hasStorage = pCity.hasStorages(); } catch { }

                    bool built = false;
                    if (!hasStorage) built = TryEnsureStockpile(pCity);

                    LogNoStockpile(pCity, hasStorage, built);
                }
            }
            catch { }
        }

        // ═══════════ 粮仓兜底 ═══════════

        /// <summary>
        /// 游牧城没有粮仓时自动补建一个。
        ///
        /// `addResourcesToRandomStockpile` 依赖 `city.storages`（`type_stockpile` 建筑），没有就放不进粮。
        /// 这里在城内找一块可建地，直接 `addBuilding("type_stockpile", ...)`。
        /// ★ 2026-12-16 修：原来写的是 `"stockpile"` —— 原版建筑 id 是 `"type_stockpile"`，
        ///   `AssetManager.buildings.get` 拿不到 → `addBuilding(null, ...)` NRE，还会留下一个 data 为空的
        ///   半成品建筑（之后 `City.countFood` 每帧 NRE 洪流）。这里顺手校验 `b.data != null`。
        /// </summary>
        internal static bool TryEnsureStockpile(City pCity)
        {
            try
            {
                if (pCity == null || pCity.data == null) return false;
                if (pCity.hasStorages()) return false;   // 已有仓储，只是满了/不可用 → 不重复建

                WorldTile tile = FindBuildTile(pCity);
                if (tile == null) return false;

                // ★ 2026-12-16 再修：建筑 id 不该猜（"stockpile"/"type_stockpile" 都不是 Asset.id，
                //   addBuilding(id) 拿不到 asset → 传 null → NRE + 半成品建筑 → 后续 TileZone.addBuildingToSet /
                //   City.countFood 每帧 NRE）。改为：从世界里已有粮仓（或建筑库 is_stockpile）直接取真实 BuildingAsset，
                //   走 addBuilding(BuildingAsset, ...) 重载。
                BuildingAsset asset = FindStockpileAsset();
                if (asset == null)
                {
                    ExtLog.Warn("NomadEconomy.TryEnsureStockpile: 找不到可用的粮仓 BuildingAsset → 放弃本次");
                    return false;
                }

                Building b = World.world.buildings.addBuilding(asset, tile, false, false, BuildPlacingType.New);
                if (b == null || b.data == null || b.asset == null)
                {
                    ExtLog.Warn("NomadEconomy.TryEnsureStockpile: addBuilding(" + asset.id + ") 未生成有效建筑（asset/data 为空）→ 放弃本次");
                    return false;
                }

                // 触发城市重建建筑列表（stockpiles / storages）
                try { World.world.cities.setDirtyBuildings(pCity); } catch { }

                _stockpilesBuilt++;
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("NomadEconomy.TryEnsureStockpile: " + e.Message);
                return false;
            }
        }

        /// <summary>在城内找一块可以放粮仓的空地。</summary>
        private static WorldTile FindBuildTile(City pCity)
        {
            try
            {
                List<TileZone> zones = pCity.zones;
                if (zones == null) return null;

                for (int zi = 0; zi < zones.Count; zi++)
                {
                    TileZone z = zones[zi];
                    if (z == null || z.tiles == null) continue;

                    WorldTile[] tiles = z.tiles;
                    for (int ti = 0; ti < tiles.Length; ti++)
                    {
                        WorldTile t = tiles[ti];
                        if (t == null) continue;
                        if (t.hasBuilding()) continue;

                        TileTypeBase ty = t.Type;
                        if (ty == null) continue;
                        if (ty.liquid || ty.ocean) continue;
                        if (!ty.can_build_on) continue;

                        TileZone tz = t.zone;
                        if (tz == null || tz.city != pCity) continue;

                        return t;
                    }
                }
            }
            catch { }
            return null;
        }

        private static int _stockpilesBuilt;

        /// <summary>
        /// 找一个真实可用的粮仓 BuildingAsset：优先从世界里已有粮仓建筑取（最可靠，不猜 id），
        /// 退而从建筑库按 is_stockpile / storage 找。找不到返回 null。
        /// </summary>
        private static BuildingAsset FindStockpileAsset()
        {
            try
            {
                // ① 世界已有粮仓
                List<City> cs = World.world != null && World.world.cities != null ? World.world.cities.list : null;
                if (cs != null)
                {
                    for (int i = 0; i < cs.Count; i++)
                    {
                        City c = cs[i];
                        if (c == null) continue;
                        List<Building> st = c.storages;
                        if (st == null) continue;
                        for (int j = 0; j < st.Count; j++)
                        {
                            Building b = st[j];
                            if (b != null && b.asset != null && b.asset.is_stockpile) return b.asset;
                        }
                    }
                    for (int i = 0; i < cs.Count; i++)
                    {
                        City c = cs[i];
                        if (c == null || c.buildings == null) continue;
                        for (int j = 0; j < c.buildings.Count; j++)
                        {
                            Building b = c.buildings[j];
                            if (b != null && b.asset != null && b.asset.storage && b.asset.city_building) return b.asset;
                        }
                    }
                }
            }
            catch { }
            try
            {
                // ② 建筑库
                if (AssetManager.buildings != null && AssetManager.buildings.list != null)
                {
                    List<BuildingAsset> all = AssetManager.buildings.list;
                    for (int i = 0; i < all.Count; i++)
                    {
                        BuildingAsset a = all[i];
                        if (a == null) continue;
                        if (a.is_stockpile) return a;
                    }
                    for (int i = 0; i < all.Count; i++)
                    {
                        BuildingAsset a = all[i];
                        if (a != null && a.storage && a.city_building) return a;
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>从该城亚种的食谱里挑一种可吃的食物资源。</summary>
        private static string PickFood(City pCity)
        {
            HashSet<string> allowed = null;
            try
            {
                Subspecies sub = pCity.getMainSubspecies();
                if (sub != null) allowed = sub.getAllowedFoodByDiet();
            }
            catch { }

            // ① 有食谱：按偏好挑一个「食谱允许 + 资源库存在」的
            if (allowed != null && allowed.Count > 0)
            {
                for (int i = 0; i < FoodPreference.Length; i++)
                {
                    string id = FoodPreference[i];
                    if (!allowed.Contains(id)) continue;
                    if (ResourceExists(id)) return id;
                }

                // ② 偏好里没有 → 从食谱里随便找一个资源库存在的
                foreach (string id in allowed)
                {
                    if (ResourceExists(id)) return id;
                }
            }

            // ③ 拿不到食谱：退回肉
            return ResourceExists("meat") ? "meat" : null;
        }

        private static bool ResourceExists(string pId)
        {
            try
            {
                if (AssetManager.resources == null) return false;
                return AssetManager.resources.get(pId) != null;
            }
            catch { return false; }
        }

        private static void LogOnce(City pCity, int pPop, int pCurrent, int pTarget,
                                    int pAdded, string pFood, bool pAtWar, int pHerd)
        {
            try
            {
                long id = pCity.getID();
                if (!_logged.Add(id)) return;

                ExtLog.Info($"NomadFood: [{pCity.name}] 人口 {pPop}，牲畜 {pHerd} 头，存粮 {pCurrent} → 目标 {pTarget}" +
                            $"，补 +{pAdded} {pFood}{(pAtWar ? "（战时掠夺）" : "（畜牧，上限=牲畜×" + HERD_FOOD_PER_HEAD + "）")}");
            }
            catch { }
        }

        private static void LogNoStockpile(City pCity, bool pHasStorage, bool pBuilt)
        {
            try
            {
                long id = pCity.getID() + 100000000L;   // 用不同命名空间，避免和补粮日志打架
                if (!_logged.Add(id)) return;

                if (pHasStorage)
                    ExtLog.Info($"NomadFood: [{pCity.name}] 有粮仓但补不进粮（已满或不可用），下个 tick 再试");
                else if (pBuilt)
                    ExtLog.Info($"NomadFood: [{pCity.name}] 没有粮仓 → 已自动补建一个 stockpile（下个 tick 开始补粮）");
                else
                    ExtLog.Warn($"NomadFood: [{pCity.name}] 无法补粮 —— 没有可用仓储建筑，且补建失败（城内无空地？）");
            }
            catch { }
        }

        public static string Stat()
        {
            return $"次数 {Ticks}，补粮城次 {CitiesFed}，累计 +{TotalAdded}，无仓储 {NoStockpile}，补建粮仓 {_stockpilesBuilt}";
        }
    }
}
