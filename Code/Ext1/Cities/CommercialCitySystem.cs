using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.Farms;
using ZongFaZhiExt.States;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 需求20：商业城市（古希腊城邦式）。
    ///
    /// ═══ 用户定的规则 ═══
    ///
    ///   ① 商业城市不会建造风车（见 FarmSystem，按城市性质）
    ///   ② 商业城市农田上限 = 城市辖区 ÷ 50（见 FarmPlotPlanner，按城市性质）
    ///   ③ 商业城市面积上限 = 其他城市的 1/4（按 zone：普通≈530 → 商业≈130；
    ///      getZoneRange 13 → 6 + 占格兜底）
    ///   ④ 商业城市军队上限 = 农耕 1.2 倍（见 NomadWarriorPatch，按城市性质）
    ///   ⑤ 商业城市更容易制造装备：BehMakeItem 尝试次数 5 → 10
    ///   ⑥ 商业城市人口上限 ×0.75（小国寡民）
    ///   ⑦ 商业城市形成条件 = 商业分（地理分 + 养成分）；**建城即判**
    ///
    /// ═══ 商业分（商业城市判定）═══
    ///
    ///   地理分（建城即有）：
    ///     沿海/湖 15（辖区液体格 ≥ 8）
    ///     海岛 15（所在岛陆地 ≤ 800 格）；单城岛 +5
    ///     附近城市人口（80 格内）≥150 +8 / ≥400 +14 / ≥800 +20
    ///     附近矿物（80 格内城市辖区 type_mineral）≥1 +8 / ≥3 +12
    ///     非游牧地形（游牧地形 < 50%）+5
    ///   养成分（后期）：
    ///     人口 ≥150 +5 / ≥300 +10 / ≥600 +15
    ///     繁荣度 ≥55 +5 / ≥65 +10 / ≥75 +15
    ///     金库 ≥200 +5 / ≥500 +8
    ///     贸易额 ≥50 +5 / ≥200 +10
    ///     市场 +5；码头 +10；首都 +5
    ///
    ///   阈值：
    ///     · 建城即判：地理分 ≥ 50 → 立刻商业（单城国 → 立刻商业国）
    ///     · 年度进入：总分 ≥ 60；商业保持：总分 ≥ 45（滞回）
    ///
    /// ═══ 建城启动金 ═══
    ///
    ///   建城即判为商业的新城：建城第一年结束时（下一次年度结算）给
    ///   **人口 × 10 gold** 的启动金（写入 city.data.ext1_comm_startup 待办标记）。
    ///
    /// ═══ 挂点 ═══
    ///
    ///   CityManager.newCity              postfix → 建城即判
    ///   City.getZoneRange(bool)          postfix → 商业 zone 半径 13→6
    ///   BehClaimZoneForCityActorBorder.tryClaimZone prefix → zone 数 ≥ 130 拒绝
    ///   ai.behaviours.CityBehBorderSteal.stealZone  prefix → 同上
    ///   City.getPopulationMaximum()      postfix → ×0.75
    ///   ai.behaviours.BehMakeItem.execute transpiler → 尝试次数 5→10
    /// </summary>
    internal static class CommercialCitySystem
    {
        public static bool Enabled = true;

        // ── 地理分权重 ──
        public const int GEO_COAST = 15;
        public const int GEO_ISLAND = 15;
        public const int GEO_SINGLE_ISLAND = 5;
        public const int GEO_NEAR_POP_1 = 8;
        public const int GEO_NEAR_POP_2 = 14;
        public const int GEO_NEAR_POP_3 = 20;
        public const int GEO_MINERAL_1 = 8;
        public const int GEO_MINERAL_3 = 12;
        public const int GEO_NONPASTORAL = 5;

        // ── 养成分权重 ──
        public const int DEV_POP_1 = 5;
        public const int DEV_POP_2 = 10;
        public const int DEV_POP_3 = 15;
        public const int DEV_PROSPERITY_1 = 5;
        public const int DEV_PROSPERITY_2 = 10;
        public const int DEV_PROSPERITY_3 = 15;
        public const int DEV_GOLD_1 = 5;
        public const int DEV_GOLD_2 = 8;
        public const int DEV_TRADE_1 = 5;
        public const int DEV_TRADE_2 = 10;
        public const int DEV_MARKET = 5;
        public const int DEV_DOCK = 10;
        public const int DEV_CAPITAL = 5;

        // ── 阈值 ──
        /// <summary>建城即判：地理分达到此值 → 立刻商业城市。</summary>
        public const int GEO_FOUND_THRESHOLD = 50;
        /// <summary>年度进入：总分达到此值 → 商业城市。</summary>
        public const int ENTER_THRESHOLD = 60;
        /// <summary>年度保持：商业城市总分不低于此值 → 保持商业。</summary>
        public const int KEEP_THRESHOLD = 45;

        // ── 判定参数 ──
        /// <summary>「附近」= 城市中心距离（格）。</summary>
        public const float NEAR_RADIUS = 80f;
        /// <summary>「海岛」= 所在岛陆地格数 ≤ 此值。</summary>
        public const int ISLAND_MAX_TILES = 800;
        /// <summary>「沿海/湖」= 辖区液体格 ≥ 此值。</summary>
        public const int COAST_LIQUID_MIN = 8;

        // ── 规则参数 ──
        /// <summary>商业城 zone 半径（普通 13；2026-12-15 方案A：6 → 5，目标半径 5×0.75=3.75）。</summary>
        public const int COMMERCIAL_ZONE_RANGE = 5;
        /// <summary>商业城 zone 数上限（2026-12-15 方案A：130 → 40；半径 3.5 先卡住，约 37 zone）。</summary>
        public const int COMMERCIAL_ZONE_CAP = 40;

        /// <summary>
        /// 商业城市「面积上限」半径（zone 坐标，距城市中心 zone 的欧氏距离）。
        ///   原版城市扩张的有效半径 = getZoneRange(13) × 0.75 ≈ 9.75 → 约 300 zone；
        ///   2026-12-15 方案A（用户定）：4.5 → **3.5** → 约 37 zone ≈ 原版 1/8（比原来小约 1/3）。
        ///   在 City.addZone 上硬拦（原版 BehClaimZoneForCityActorBorder.tryClaimZone 不受 range 限制 → 面积会自己长大）。
        /// </summary>
        public const float COMMERCIAL_ZONE_CAP_RADIUS = 3.5f;
        /// <summary>商业城人口上限倍率（小国寡民）。</summary>
        public const float POP_MAX_MULTIPLIER = 0.75f;
        /// <summary>建城启动金 = 人口 × 此值（建城第一年结束时发放）。</summary>
        public const int STARTER_GOLD_PER_POP = 10;

        // ── 新国家建城：商业概率（2026-12-15 用户定）──
        /// <summary>新国家首城 → 商业城邦的最低概率。</summary>
        public const float MIN_COMMERCIAL_PROB = 0.10f;
        /// <summary>新国家首城 → 商业城邦的最高概率。</summary>
        public const float MAX_COMMERCIAL_PROB = 0.80f;
        /// <summary>地理分达到此值 → 概率封顶 80%。</summary>
        public const float GEO_FOR_MAX_PROB = 55f;

        /// <summary>city.data：建城启动金待办标记。</summary>
        public const string KeyStartup = "ext1_comm_startup";

        public static int Foundings, StartupGold, BlockedZones;
        /// <summary>商业城面积收缩时：划给本国其他城市的 zone 数 / 仍弃地的 zone 数（2026-12-16）。</summary>
        public static int ReassignedZones, AbandonedZones;
        public static int NewCountryCommercial, NewCountryAgrarian, NewCountryNomadic;

        // ── 运行态 ──
        private static bool _patched;
        private static int _year = int.MinValue;
        private static int _worldSeed = int.MinValue;

        public static void Reset()
        {
            _year = int.MinValue;
            _worldSeed = int.MinValue;
            Foundings = StartupGold = BlockedZones = 0;
            ReassignedZones = AbandonedZones = 0;
            NewCountryCommercial = NewCountryAgrarian = NewCountryNomadic = 0;
        }

        public static string Stat()
        {
            return $"新国家首城：商业 {NewCountryCommercial} / 农耕 {NewCountryAgrarian} / 游牧 {NewCountryNomadic}；" +
                   $"扩张城建城即判 {Foundings} 次，启动金 {StartupGold} gold，面积拦截 {BlockedZones} 次";
        }

        /// <summary>
        /// 新国家首城的「商业概率」：10% ~ 80%，按地理分线性抬高。
        ///   p = clamp(0.10 + 0.70 × 地理分 / 70, 10%, 80%)
        ///   例：地理分 0 → 10%；15 → 25%；35 → 45%；50 → 60%；70+ → 80%。
        /// </summary>
        public static float ProbabilityFromGeo(int pGeo)
        {
            if (pGeo < 0) pGeo = 0;
            float p = MIN_COMMERCIAL_PROB + (MAX_COMMERCIAL_PROB - MIN_COMMERCIAL_PROB) * ((float)pGeo / GEO_FOR_MAX_PROB);
            if (p < MIN_COMMERCIAL_PROB) p = MIN_COMMERCIAL_PROB;
            if (p > MAX_COMMERCIAL_PROB) p = MAX_COMMERCIAL_PROB;
            return p;
        }

        // ═══════════ 评分 ═══════════

        public struct Score
        {
            public int Geo;
            public int Dev;
            public int Total { get { return Geo + Dev; } }
        }

        /// <summary>
        /// 计算一座城市的商业分（地理分 + 养成分）。
        /// pFounding=true：建城那一刻——其他城市人口都还是 0，
        /// 所以「附近城市人口」改用「附近城市数量」当代理（取两者较大档）。
        /// </summary>
        public static Score Calculate(City pCity, bool pFounding = false)
        {
            Score s = new Score();
            if (pCity == null) return s;

            try
            {
                int pop = 0;
                try { pop = pCity.getPopulationPeople(); } catch { }
                if (pop < 0) pop = 0;

                // ── 地理分 ──
                if (CountLiquidTiles(pCity) >= COAST_LIQUID_MIN) s.Geo += GEO_COAST;

                int islandTiles = IslandTileCount(pCity);
                if (islandTiles > 0 && islandTiles <= ISLAND_MAX_TILES)
                {
                    s.Geo += GEO_ISLAND;
                    if (CountCitiesOnIsland(pCity) <= 1) s.Geo += GEO_SINGLE_ISLAND;
                }

                int nearScore = 0;
                int nearPop = NearbyPopulation(pCity);
                if (nearPop >= 800) nearScore = GEO_NEAR_POP_3;
                else if (nearPop >= 400) nearScore = GEO_NEAR_POP_2;
                else if (nearPop >= 150) nearScore = GEO_NEAR_POP_1;

                // 建城时其他城人口都是 0 → 用「附近城市数量」当人口潜力代理
                if (pFounding)
                {
                    int nearCities = NearbyCityCount(pCity);
                    int cntScore = nearCities >= 5 ? GEO_NEAR_POP_3
                                 : nearCities >= 3 ? GEO_NEAR_POP_2
                                 : nearCities >= 1 ? GEO_NEAR_POP_1 : 0;
                    if (cntScore > nearScore) nearScore = cntScore;
                }
                s.Geo += nearScore;

                int minerals = NearbyMinerals(pCity);
                if (minerals >= 3) s.Geo += GEO_MINERAL_3;
                else if (minerals >= 1) s.Geo += GEO_MINERAL_1;

                float ratio;
                StateKind terrain = StateKindSystem.TerrainKindOf(pCity, out ratio);
                if (terrain != StateKind.Nomadic) s.Geo += GEO_NONPASTORAL;

                // ── 养成分 ──
                if (pop >= 600) s.Dev += DEV_POP_3;
                else if (pop >= 300) s.Dev += DEV_POP_2;
                else if (pop >= 150) s.Dev += DEV_POP_1;

                int pros = -1;
                try { pCity.data.get("ext1_econ_prosperity", out pros, -1); } catch { }
                if (pros >= 75) s.Dev += DEV_PROSPERITY_3;
                else if (pros >= 65) s.Dev += DEV_PROSPERITY_2;
                else if (pros >= 55) s.Dev += DEV_PROSPERITY_1;

                int gold = 0;
                try { gold = pCity.getResourcesAmount("gold"); } catch { }
                if (gold >= 500) s.Dev += DEV_GOLD_2;
                else if (gold >= 200) s.Dev += DEV_GOLD_1;

                int trade = 0;
                try { pCity.data.get("ext1_econ_trade", out trade, 0); } catch { }
                if (trade >= 200) s.Dev += DEV_TRADE_2;
                else if (trade >= 50) s.Dev += DEV_TRADE_1;

                if (HasBuilding(pCity, "type_market")) s.Dev += DEV_MARKET;
                if (HasBuilding(pCity, "type_docks")) s.Dev += DEV_DOCK;

                bool capital = false;
                try { capital = pCity.kingdom != null && pCity.kingdom.capital == pCity; } catch { }
                if (capital) s.Dev += DEV_CAPITAL;
            }
            catch (Exception e)
            {
                ExtLog.Debug("Commercial.Calculate: " + e.Message);
            }

            return s;
        }

        // ═══════════ 地理判定素材 ═══════════

        private static bool HasBuilding(City pCity, string pType)
        {
            try { return pCity.hasBuildingType(pType, true, null); }
            catch { return false; }
        }

        private static int CountLiquidTiles(City pCity)
        {
            int n = 0;
            try
            {
                List<TileZone> zones = pCity.zones;
                if (zones == null) return 0;

                for (int zi = 0; zi < zones.Count; zi++)
                {
                    TileZone z = zones[zi];
                    if (z == null || z.tiles == null) continue;

                    WorldTile[] tiles = z.tiles;
                    for (int ti = 0; ti < tiles.Length; ti++)
                    {
                        WorldTile t = tiles[ti];
                        if (t == null) continue;

                        bool liquid = false;
                        try
                        {
                            TileTypeBase mt = t.main_type;
                            if (mt != null && (mt.liquid || mt.ocean)) liquid = true;
                        }
                        catch { }
                        if (!liquid)
                        {
                            try
                            {
                                TileTypeBase tt = t.Type;
                                if (tt != null && (tt.liquid || tt.ocean)) liquid = true;
                            }
                            catch { }
                        }
                        if (liquid) n++;
                    }
                }
            }
            catch { }
            return n;
        }

        private static int IslandTileCount(City pCity)
        {
            try
            {
                WorldTile t = pCity.getTile(true);
                if (t == null) return 0;
                MapRegion r = t.region;
                if (r == null) return 0;
                TileIsland isl = r.island;
                if (isl == null) return 0;
                return isl.getTileCount();
            }
            catch { return 0; }
        }

        private static int CountCitiesOnIsland(City pCity)
        {
            int n = 1;
            try
            {
                WorldTile t = pCity.getTile(true);
                if (t == null) return 1;

                List<Kingdom> ks = World.world.kingdoms.list;
                for (int ki = 0; ki < ks.Count; ki++)
                {
                    Kingdom k = ks[ki];
                    if (k == null) continue;
                    List<City> cs = k.cities;
                    if (cs == null) continue;
                    for (int ci = 0; ci < cs.Count; ci++)
                    {
                        City c = cs[ci];
                        if (c == null || c == pCity) continue;
                        WorldTile ct = null;
                        try { ct = c.getTile(true); } catch { }
                        if (ct == null) continue;
                        bool same = false;
                        try { same = ct.isSameIsland(t); } catch { }
                        if (same) n++;
                    }
                }
            }
            catch { }
            return n;
        }

        private static int NearbyPopulation(City pCity)
        {
            int sum = 0;
            try
            {
                Vector2 center = pCity.city_center;
                List<Kingdom> ks = World.world.kingdoms.list;
                for (int ki = 0; ki < ks.Count; ki++)
                {
                    Kingdom k = ks[ki];
                    if (k == null) continue;
                    List<City> cs = k.cities;
                    if (cs == null) continue;
                    for (int ci = 0; ci < cs.Count; ci++)
                    {
                        City c = cs[ci];
                        if (c == null || c == pCity) continue;
                        if (Vector2.Distance(center, c.city_center) > NEAR_RADIUS) continue;
                        int pop = 0;
                        try { pop = c.getPopulationPeople(); } catch { }
                        if (pop > 0) sum += pop;
                    }
                }
            }
            catch { }
            return sum;
        }

        /// <summary>附近城市数量（80 格内，不含自己）。建城时用来代替「附近城市人口」。</summary>
        private static int NearbyCityCount(City pCity)
        {
            int n = 0;
            try
            {
                Vector2 center = pCity.city_center;
                List<Kingdom> ks = World.world.kingdoms.list;
                for (int ki = 0; ki < ks.Count; ki++)
                {
                    Kingdom k = ks[ki];
                    if (k == null) continue;
                    List<City> cs = k.cities;
                    if (cs == null) continue;
                    for (int ci = 0; ci < cs.Count; ci++)
                    {
                        City c = cs[ci];
                        if (c == null || c == pCity) continue;
                        if (Vector2.Distance(center, c.city_center) > NEAR_RADIUS) continue;
                        n++;
                    }
                }
            }
            catch { }
            return n;
        }

        /// <summary>贵金属/宝石类矿藏（金/银/宝石/秘银/精金）。</summary>
        private static bool IsPreciousMineral(string pAssetId)
        {
            if (string.IsNullOrEmpty(pAssetId)) return false;
            return pAssetId == "mineral_gold" || pAssetId == "mineral_silver"
                || pAssetId == "mineral_gems" || pAssetId == "mineral_mythril"
                || pAssetId == "mineral_adamantine";
        }

        private static int NearbyMinerals(City pCity)
        {
            int n = 0;
            try
            {
                Vector2 center = pCity.city_center;
                List<Kingdom> ks = World.world.kingdoms.list;
                for (int ki = 0; ki < ks.Count; ki++)
                {
                    Kingdom k = ks[ki];
                    if (k == null) continue;
                    List<City> cs = k.cities;
                    if (cs == null) continue;
                    for (int ci = 0; ci < cs.Count; ci++)
                    {
                        City c = cs[ci];
                        if (c == null) continue;
                        if (Vector2.Distance(center, c.city_center) > NEAR_RADIUS) continue;

                        List<Building> list = null;
                        try { list = c.getBuildingListOfType("type_mineral"); } catch { }
                        if (list != null)
                        {
                            for (int bi = 0; bi < list.Count; bi++)
                            {
                                Building b = list[bi];
                                if (b == null || b.asset == null) continue;
                                if (IsPreciousMineral(b.asset.id)) n++;
                            }
                        }
                        if (n >= 3) return n;
                    }
                }
            }
            catch { }
            return n;
        }

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ① 建城即判
            try
            {
                MethodInfo m = typeof(CityManager).GetMethod("newCity",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(CommercialCitySystem), nameof(NewCityPostfix)));
                    ExtLog.Info("Commercial: 已挂 CityManager.newCity（建城即判）");
                }
                else ExtLog.Warn("Commercial: 未找到 CityManager.newCity");
            }
            catch (Exception e) { ExtLog.Warn("Commercial: newCity 挂载失败 " + e.Message); }

            // ② 面积上限：zone 半径 13 → 6
            try
            {
                MethodInfo m = typeof(City).GetMethod("getZoneRange",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(CommercialCitySystem), nameof(ZoneRangePostfix)));
                    ExtLog.Info("Commercial: 已挂 City.getZoneRange（商业 zone 半径 6）");
                }
                else ExtLog.Warn("Commercial: 未找到 getZoneRange");
            }
            catch (Exception e) { ExtLog.Warn("Commercial: getZoneRange 挂载失败 " + e.Message); }

            // ②-b 面积硬上限：City.addZone 前缀（所有扩地路径的汇合点：actor 领格 / 原版扩张 / 夺格 / 刷边界 / 读档）
            try
            {
                MethodInfo m = typeof(City).GetMethod("addZone",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(CommercialCitySystem), nameof(AddZonePrefix)));
                    ExtLog.Info($"Commercial: 已挂 City.addZone（商业面积硬上限：半径 {COMMERCIAL_ZONE_CAP_RADIUS} 格 / {COMMERCIAL_ZONE_CAP} zone）");
                }
                else ExtLog.Warn("Commercial: 未找到 City.addZone");
            }
            catch (Exception e) { ExtLog.Warn("Commercial: addZone 挂载失败 " + e.Message); }

            // ③ 面积兜底：领格
            try
            {
                Type t = FarmSystem.FindGameType("BehClaimZoneForCityActorBorder");
                if (t == null) t = AccessTools.TypeByName("BehClaimZoneForCityActorBorder");
                MethodInfo m = null;
                if (t != null)
                {
                    MethodInfo[] ms = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    for (int i = 0; i < ms.Length; i++)
                    {
                        if (ms[i].Name == "tryClaimZone") { m = ms[i]; break; }
                    }
                }
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(CommercialCitySystem), nameof(TryClaimPrefix)));
                    ExtLog.Info("Commercial: 已挂 BehClaimZoneForCityActorBorder.tryClaimZone（面积兜底）");
                }
                else ExtLog.Warn("Commercial: 未找到 tryClaimZone");
            }
            catch (Exception e) { ExtLog.Warn("Commercial: tryClaimZone 挂载失败 " + e.Message); }

            // ④ 面积兜底：夺格
            try
            {
                Type t = FarmSystem.FindGameType("CityBehBorderSteal");
                MethodInfo m = t != null ? t.GetMethod("stealZone",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(CommercialCitySystem), nameof(StealZonePrefix)));
                    ExtLog.Info("Commercial: 已挂 CityBehBorderSteal.stealZone（面积兜底）");
                }
                else ExtLog.Warn("Commercial: 未找到 stealZone");
            }
            catch (Exception e) { ExtLog.Warn("Commercial: stealZone 挂载失败 " + e.Message); }

            // ⑤ 人口上限 ×0.75
            try
            {
                MethodInfo m = typeof(City).GetMethod("getPopulationMaximum",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(CommercialCitySystem), nameof(PopMaxPostfix)));
                    ExtLog.Info("Commercial: 已挂 City.getPopulationMaximum（商业 ×0.75）");
                }
                else ExtLog.Warn("Commercial: 未找到 getPopulationMaximum");
            }
            catch (Exception e) { ExtLog.Warn("Commercial: getPopulationMaximum 挂载失败 " + e.Message); }

            // ⑥ 制造装备尝试次数 5 → 10
            try
            {
                Type t = FarmSystem.FindGameType("BehMakeItem");
                MethodInfo m = t != null ? t.GetMethod("execute",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                if (m != null)
                {
                    pHarmony.Patch(m, transpiler: new HarmonyMethod(typeof(CommercialCitySystem), nameof(MakeItemTranspiler)));
                    ExtLog.Info("Commercial: 已挂 BehMakeItem.execute（商业尝试次数 ×2）");
                }
                else ExtLog.Warn("Commercial: 未找到 BehMakeItem.execute");
            }
            catch (Exception e) { ExtLog.Warn("Commercial: BehMakeItem 挂载失败 " + e.Message); }

            _patched = true;
        }

        // ═══════════ ① 建城即判 ═══════════

        private static void NewCityPostfix(City __result)
        {
            try
            {
                if (!Enabled || __result == null || __result.data == null) return;

                City c = __result;
                Kingdom k = null;
                try { k = c.kingdom; } catch { }
                if (k == null) return;
                // 2026-12-26：nomads_human等野国不是文明国家；野人/动物城市不得写入国家性质、国号或商业建国奖励。
                // 正常王国 k.wild=false且isCiv=true；流寇特殊国仍保留既有 IsBandit 处理。
                try { if (k.wild || !k.isCiv()) return; } catch { return; }

                // 是否「新国家首城」：除新城外，该国没有别的城
                // （k.cities 可能还没刷新，所以数「除新城之外还有没有别的城」）
                int others = 0;
                try
                {
                    List<City> cs = k.cities;
                    if (cs != null)
                    {
                        for (int ci = 0; ci < cs.Count; ci++)
                        {
                            City x = cs[ci];
                            if (x != null && x != c
                                && StateKindSystem.GetCityKind(x) != StateKind.Stronghold) others++;
                        }
                    }
                }
                catch { }
                bool newCountry = others == 0;

                // 新城的名字在 newCity 时还没生成 → 用国名兜底
                string cname = "";
                try { cname = c.name; } catch { }
                if (string.IsNullOrEmpty(cname)) { try { cname = k.name; } catch { } }
                if (string.IsNullOrEmpty(cname)) cname = "新城";

                // ═══ ① 新国家建立（新文明/新国家的第一座城）═══
                //   游牧地形优先 → 游牧（不走概率，交给常规判定/奖励初始牲畜）
                //   否则掷概率：商业 10%~80%（按地理分）/ 否则农耕
                if (newCountry)
                {
                    float ratio;
                    StateKind terrain = StateKindSystem.TerrainKindOf(c, out ratio);

                    if (terrain == StateKind.Nomadic)
                    {
                        // 只定城市性质=游牧；国家性质交给常规 AutoClassify（它还会补游牧国号 + 初始牲畜）
                        StateKindSystem.ForceCityKind(c, StateKind.Nomadic);
                        NewCountryNomadic++;
                        ExtLog.Info($"Commercial: [{cname}] 新国家建城：游牧地形 {ratio * 100f:0}% → 游牧（不走商业概率）");
                        return;
                    }

                    Score s = Calculate(c, true);
                    float p = ProbabilityFromGeo(s.Geo);

                    float roll;
                    try { roll = Randy.randomFloat(0f, 1f); }
                    catch { roll = UnityEngine.Random.value; }

                    if (roll < p)
                    {
                        // 商业城邦：**强制商业**（新国家的商业城邦不会因第二年分数不够掉回农耕）
                        StateKindSystem.ForceCityKind(c, StateKind.Commercial, true);
                        StateKindSystem.ForceKingdomKind(k, StateKind.Commercial);
                        try { c.data.set(KeyStartup, 1); } catch { }

                        NewCountryCommercial++;
                        ExtLog.Info($"Commercial: [{cname}] 新国家建城 → 商业城邦（商业概率 {p * 100f:0}%，掷出 {roll:0.00}，地理分 {s.Geo}）");

                        // 史官：商业城邦立国
                        try { ZongFaZhiExt.Chronicle.Ext1Chronicle.CommercialFounded(k); } catch { }
                    }
                    else
                    {
                        // 农耕国
                        StateKindSystem.ForceCityKind(c, StateKind.Agrarian);
                        StateKindSystem.ForceKingdomKind(k, StateKind.Agrarian);

                        NewCountryAgrarian++;
                        ExtLog.Info($"Commercial: [{cname}] 新国家建城 → 农耕国（商业概率 {p * 100f:0}%，掷出 {roll:0.00}，地理分 {s.Geo}）");
                    }
                    return;
                }

                // ═══ ② 已有国家扩张建新城 ═══
                //   先掷 1/3：命中 → 据点（需求22）；未中 → 照旧「建城即判」（geo≥50 → 商业城市）
                {
                    float sroll;
                    try { sroll = Randy.randomFloat(0f, 1f); }
                    catch { sroll = UnityEngine.Random.value; }

                    if (sroll < StrongholdSystem.FOUND_CHANCE)
                    {
                        StateKindSystem.ForceCityKind(c, StateKind.Stronghold);
                        StrongholdSystem.Foundings++;
                        try
                        {
                            int sy = 0;
                            try { sy = Date.getCurrentYear(); } catch { }
                            c.data.set(StrongholdSystem.KeySince, sy);
                        }
                        catch { }
                        int spop = 0;
                        try { spop = c.getPopulationPeople(); } catch { }
                        // 2026-12-16 晚：记录所在岛陆地格数，便于验证「扩张建据点最小陆地减半（岛 150/zone 32）」
                        int islandTiles = 0;
                        try
                        {
                            WorldTile it = c.getTile(false);
                            if (it != null && it.region != null && it.region.island != null) islandTiles = it.region.island.getTileCount();
                        }
                        catch { }
                        string islandTxt = islandTiles > 0 ? (islandTiles < 300 ? $"岛 {islandTiles} 格（小岛据点，<300 原版门槛，减半阈值 150）" : $"岛 {islandTiles} 格") : "";
                        ExtLog.Info($"Commercial: [{cname}] 扩张新城 → 据点（{(StrongholdSystem.FOUND_CHANCE >= 1f ? "必为据点" : StrongholdSystem.FOUND_CHANCE * 100f + "% 概率命中，掷出 " + sroll.ToString("0.00"))}，人口 {spop}；面积 1/10、居民上限 10、可驻军 20" + (islandTxt.Length > 0 ? "；" + islandTxt : "") + "）");
                        return;
                    }

                    Score s = Calculate(c);
                    if (s.Geo < GEO_FOUND_THRESHOLD) return;

                    StateKindSystem.ForceCityKind(c, StateKind.Commercial);
                    try { c.data.set(KeyStartup, 1); } catch { }

                    Foundings++;

                    int pop = 0;
                    try { pop = c.getPopulationPeople(); } catch { }
                    ExtLog.Info($"Commercial: [{cname}] 扩张新城 → 建城即判为商业城市（地理分 {s.Geo}，人口 {pop}；多城国不判商业）");

                    // 史官：建城即判商业城市
                    try { ZongFaZhiExt.Chronicle.Ext1Chronicle.CommercialCityFounded(k, cname); } catch { }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Commercial.NewCityPostfix: " + e.Message);
            }
        }

        // ═══════════ ② 面积上限 ═══════════

        /// <summary>城市中心 zone（城市格所在的 zone）。</summary>
        private static TileZone CityCenterZone(City pCity)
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

        /// <summary>
        /// City.addZone 前缀：商业城市超出「半径 4.5 格 / 130 zone」→ 拒绝加 zone。
        /// 覆盖所有扩地路径（actor 领格 BehClaimZoneForCityActorBorder、原版扩张、夺格、刷边界、读档）。
        /// </summary>
        private static bool AddZonePrefix(City __instance, TileZone __0)
        {
            if (!Enabled || __instance == null || __0 == null) return true;

            try
            {
                if (StateKindSystem.GetCityKind(__instance) != StateKind.Commercial) return true;

                int count = 0;
                try { count = __instance.countZones(); } catch { }
                if (count >= COMMERCIAL_ZONE_CAP)
                {
                    BlockedZones++;
                    if (BlockedZones <= 5 || (BlockedZones % 50) == 0)
                        ExtLog.Info($"Commercial: [{__instance.name}] 面积上限拦截 —— zone 数 {count} ≥ {COMMERCIAL_ZONE_CAP}（累计 {BlockedZones}）");
                    return false;
                }

                TileZone center = CityCenterZone(__instance);
                if (center != null)
                {
                    int dx = __0.x - center.x;
                    int dy = __0.y - center.y;
                    float r = COMMERCIAL_ZONE_CAP_RADIUS;
                    if (dx * dx + dy * dy > r * r)
                    {
                        BlockedZones++;
                        if (BlockedZones <= 5 || (BlockedZones % 50) == 0)
                            ExtLog.Info($"Commercial: [{__instance.name}] 面积上限拦截 —— zone({__0.x},{__0.y}) 距中心 ({dx},{dy}) 超出半径 {r}（zones {count}；累计 {BlockedZones}）");
                        return false;
                    }
                }
            }
            catch { }
            return true;
        }

        /// <summary>
        /// 给商业城收缩时被收回的 zone 找接收城（2026-12-16）：
        ///   同国、活着的「普通城市」（农耕/游牧；商业城也超限、据点有半径 3 上限、殖民地是独立国，均排除）；
        ///   优先与该 zone 相邻的（zone.neighbours 里有属它的 zone），其次取最近的。
        /// </summary>
        private static City FindReceiverCity(City pSource, TileZone pZone)
        {
            try
            {
                if (pSource == null || pZone == null) return null;
                Kingdom k = pSource.kingdom;
                if (k == null) return null;
                List<City> cs = k.cities;
                if (cs == null || cs.Count < 2) return null;

                City bestAdj = null, bestAny = null;
                float bestAdjD = float.MaxValue, bestAnyD = float.MaxValue;

                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c.data == null || c == pSource) continue;
                    try { if (c.isRekt() || !c.isAlive() || c.kingdom != k) continue; } catch { continue; }

                    StateKind ck = StateKind.Agrarian;
                    try { ck = StateKindSystem.GetCityKind(c); } catch { }
                    if (ck == StateKind.Commercial || ck == StateKind.Stronghold || ck == StateKind.Colony) continue;

                    float d = ZoneDistToCity(pZone, c);
                    if (d < bestAnyD) { bestAnyD = d; bestAny = c; }

                    bool adj = false;
                    TileZone[] nbs = pZone.neighbours;
                    if (nbs != null)
                    {
                        for (int ni = 0; ni < nbs.Length; ni++)
                        {
                            TileZone nz = nbs[ni];
                            if (nz != null && nz.city == c) { adj = true; break; }
                        }
                    }
                    if (adj && d < bestAdjD) { bestAdjD = d; bestAdj = c; }
                }
                if (bestAdj != null) return bestAdj;
                return bestAny;
            }
            catch { return null; }
        }

        /// <summary>zone 到某城最近 zone 的曼哈顿距离（zone 坐标）。</summary>
        private static float ZoneDistToCity(TileZone pZone, City pCity)
        {
            try
            {
                List<TileZone> zs = pCity.zones;
                if (zs == null) return float.MaxValue;
                float best = float.MaxValue;
                for (int i = 0; i < zs.Count; i++)
                {
                    TileZone z = zs[i];
                    if (z == null) continue;
                    float d = Math.Abs(z.x - pZone.x) + Math.Abs(z.y - pZone.y);
                    if (d < best) best = d;
                }
                return best;
            }
            catch { return float.MaxValue; }
        }

        /// <summary>年度收缩：商业城市已超半径的 zone 收回（老存档/读档前已超限的情况）。</summary>
        private static void TrimCommercialCity(City pCity)
        {
            try
            {
                if (pCity == null || pCity.data == null) return;
                if (StateKindSystem.GetCityKind(pCity) != StateKind.Commercial) return;

                TileZone center = CityCenterZone(pCity);
                if (center == null) return;

                List<TileZone> zs = pCity.zones;
                if (zs == null) return;

                float r = COMMERCIAL_ZONE_CAP_RADIUS;
                float r2 = r * r;

                List<TileZone> excess = new List<TileZone>();
                for (int i = 0; i < zs.Count; i++)
                {
                    TileZone z = zs[i];
                    if (z == null || z == center) continue;
                    int dx = z.x - center.x;
                    int dy = z.y - center.y;
                    if (dx * dx + dy * dy > r2) excess.Add(z);
                }

                // 2026-12-16 用户需求：转商业后面积缩小，被收回的 zone 不再直接弃地——
                //   优先「划给附近的本国普通城市」（相邻优先，其次最近）；没有可接收的同国城市才弃地。
                int before = zs.Count;
                int removed = 0;
                int reassigned = 0, abandoned = 0;
                for (int i = 0; i < excess.Count; i++)
                {
                    TileZone z = excess[i];
                    City recv = FindReceiverCity(pCity, z);
                    bool moved = false;
                    if (recv != null)
                    {
                        try
                        {
                            recv.addZone(z);          // addZone 内部会先让源城 removeZone
                            if (z.city == recv) moved = true;
                        }
                        catch { }
                    }
                    if (moved)
                    {
                        reassigned++;
                        ReassignedZones++;
                        ExtLog.Info($"Commercial: [{pCity.name}] 面积收缩 → zone({z.x},{z.y}) 划给本国城市 [{recv.name}]");
                    }
                    else
                    {
                        try { pCity.removeZone(z); removed++; abandoned++; AbandonedZones++; } catch { }
                    }
                }
                if (removed > 0 || reassigned > 0)
                {
                    int after = before;
                    try { after = pCity.countZones(); } catch { }
                    ExtLog.Info($"Commercial: [{pCity.name}] 面积收缩 {before} → {after} zone（商业上限：半径 {r} 格 / {COMMERCIAL_ZONE_CAP} zone；划给本国城市 {reassigned} 个，弃地 {abandoned} 个）");
                }

                // 诊断：当前规模
                float maxD2 = 0f;
                int cnt = 0;
                for (int i = 0; i < zs.Count; i++)
                {
                    TileZone z = zs[i];
                    if (z == null) continue;
                    cnt++;
                    int dx = z.x - center.x;
                    int dy = z.y - center.y;
                    float d2 = dx * dx + dy * dy;
                    if (d2 > maxD2) maxD2 = d2;
                }
                if (cnt > 0)
                {
                    ExtLog.Info($"CommercialDiag: [{pCity.name}] zones={cnt} 最远={Math.Sqrt(maxD2):0.0} 格（上限半径 {r}）");
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Commercial.TrimCommercialCity: " + e.Message);
            }
        }

        private static void ZoneRangePostfix(City __instance, ref int __result)
        {
            try
            {
                if (!Enabled || __instance == null) return;
                if (StateKindSystem.GetCityKind(__instance) != StateKind.Commercial) return;
                if (__result > COMMERCIAL_ZONE_RANGE) __result = COMMERCIAL_ZONE_RANGE;
                // 目标半径 = range × 0.75 = 3.75，硬上限 3.5 → 长到 3.5 被拦（约 37 zone）
            }
            catch { }
        }

        private static bool TryClaimPrefix(Actor __0, ref ai.behaviours.BehResult __result)
        {
            try
            {
                if (!Enabled || __0 == null) return true;

                City c = null;
                try { c = __0.city; } catch { }
                if (c == null) return true;
                if (StateKindSystem.GetCityKind(c) != StateKind.Commercial) return true;

                int zones = 0;
                try { zones = c.countZones(); } catch { }
                if (zones < COMMERCIAL_ZONE_CAP) return true;

                __result = ai.behaviours.BehResult.Continue;
                BlockedZones++;
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static bool StealZonePrefix(TileZone __0, City __1)
        {
            try
            {
                if (!Enabled || __1 == null) return true;
                if (StateKindSystem.GetCityKind(__1) != StateKind.Commercial) return true;

                int zones = 0;
                try { zones = __1.countZones(); } catch { }
                if (zones < COMMERCIAL_ZONE_CAP) return true;

                BlockedZones++;
                return false;
            }
            catch
            {
                return true;
            }
        }

        // ═══════════ ⑤ 人口上限 ═══════════

        private static void PopMaxPostfix(City __instance, ref int __result)
        {
            try
            {
                if (!Enabled || __instance == null) return;
                if (__result <= 0) return;
                if (StateKindSystem.GetCityKind(__instance) != StateKind.Commercial) return;

                int v = (int)Math.Floor(__result * (double)POP_MAX_MULTIPLIER + 0.5);
                if (v < 1) v = 1;
                __result = v;
            }
            catch { }
        }

        // ═══════════ ⑥ 制造装备尝试次数 ═══════════

        private static IEnumerable<CodeInstruction> MakeItemTranspiler(IEnumerable<CodeInstruction> pInstructions)
        {
            List<CodeInstruction> list = new List<CodeInstruction>(pInstructions);

            try
            {
                MethodInfo helper = typeof(CommercialCitySystem).GetMethod(
                    nameof(GetMakeItemAttempts), BindingFlags.Public | BindingFlags.Static);
                if (helper == null) return list;

                int patched = 0;

                for (int i = 0; i < list.Count - 1; i++)
                {
                    CodeInstruction ci = list[i];
                    if (ci.opcode != OpCodes.Ldc_I4_5) continue;

                    CodeInstruction next = list[i + 1];
                    if (next.opcode != OpCodes.Blt && next.opcode != OpCodes.Blt_S
                        && next.opcode != OpCodes.Blt_Un && next.opcode != OpCodes.Blt_Un_S)
                        continue;

                    // ldc.i4.5 → ldarg.1; ldc.i4.5; call int GetMakeItemAttempts(Actor, int)
                    list[i] = new CodeInstruction(OpCodes.Ldarg_1)
                    {
                        labels = ci.labels,
                        blocks = ci.blocks
                    };
                    list.Insert(i + 1, new CodeInstruction(OpCodes.Ldc_I4_5));
                    list.Insert(i + 2, new CodeInstruction(OpCodes.Call, helper));

                    patched++;
                    i += 2;
                }

                if (patched > 0)
                    ExtLog.Info($"Commercial: BehMakeItem 尝试次数 helper 已插入 {patched} 处");
            }
            catch (Exception e)
            {
                ExtLog.Debug("Commercial.MakeItemTranspiler: " + e.Message);
            }

            return list;
        }

        /// <summary>商业城市每次制造装备的尝试次数（5 → 10）。</summary>
        public static int GetMakeItemAttempts(Actor pActor, int pBase)
        {
            try
            {
                if (pActor != null && pActor.city != null
                    && StateKindSystem.GetCityKind(pActor.city) == StateKind.Commercial)
                    return pBase * 2;
            }
            catch { }
            return pBase;
        }

        // ═══════════ 建城启动金 ═══════════

        /// <summary>每年一次：处理「建城第一年结束」的启动金（人口 × 10 gold）。</summary>
        public static void AnnualTick()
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

                List<Kingdom> ks = World.world.kingdoms.list;
                if (ks == null) return;

                for (int ki = 0; ki < ks.Count; ki++)
                {
                    Kingdom k = ks[ki];
                    if (k == null) continue;
                    List<City> cs = k.cities;
                    if (cs == null) continue;

                    for (int ci = 0; ci < cs.Count; ci++)
                    {
                        City c = cs[ci];
                        if (c == null || c.data == null) continue;

                        int pending = 0;
                        try { c.data.get(KeyStartup, out pending, 0); } catch { }
                        if (pending <= 0) continue;

                        try { c.data.set(KeyStartup, 0); } catch { }

                        if (StateKindSystem.GetCityKind(c) != StateKind.Commercial) continue;

                        int pop = 0;
                        try { pop = c.getPopulationPeople(); } catch { }
                        if (pop <= 0) continue;

                        int gold = pop * STARTER_GOLD_PER_POP;
                        int added = 0;
                        try { added = c.addResourcesToRandomStockpile("gold", gold); } catch { }

                        StartupGold += added;

                        ExtLog.Info($"Commercial: [{c.name}] 建城第一年结束：人口 {pop} → 启动金 {added} gold" +
                                    $"（{STARTER_GOLD_PER_POP}/人）");
                    }
                }

                // 面积上限：每年检查所有商业城市 —— 超出半径的 zone 收回（老存档/读档前已超限的兜底）
                for (int ki = 0; ki < ks.Count; ki++)
                {
                    Kingdom k2 = ks[ki];
                    if (k2 == null) continue;
                    List<City> cs2 = k2.cities;
                    if (cs2 == null) continue;
                    for (int ci = 0; ci < cs2.Count; ci++)
                    {
                        City c2 = cs2[ci];
                        if (c2 == null || c2.data == null) continue;
                        try { if (c2.isRekt() || !c2.isAlive()) continue; } catch { continue; }
                        try { TrimCommercialCity(c2); } catch { }
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Commercial.AnnualTick: " + e.Message);
            }
        }
    }
}
