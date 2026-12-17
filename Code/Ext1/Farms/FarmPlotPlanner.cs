using System;
using System.Collections.Generic;
using UnityEngine;
using ZongFaZhiExt.Cities;
using ZongFaZhiExt.States;

namespace ZongFaZhiExt.Farms
{
    /// <summary>
    /// 需求14：无风车耕地 —— 矩形农庄规划器。
    ///
    /// ═══ 原版机制（调查结论）═══
    ///
    ///   · `CityBehCheckCitizenTasks.execute` 里 `hasBuildingType("type_windmill")`
    ///     为假就**不指派农夫**，`BehFindTileForFarm` 永远不会执行。
    ///   · 候选池 `calculated_place_for_farms` 由 `CityBehCheckFarms.checkZone` 填充，
    ///     范围是「风车 9 格内 + 本城 zone + can_be_farm」，同样依赖风车。
    ///   · 成型靠 `MapAction.terraformTop(tile, TopTileLibrary.field, false)`。
    ///   · 播种靠 `BuildingManager.addBuilding("wheat", tile, ...)`。
    ///   · 退化由 `WorldBehaviourActions.updateFarmDecay` 处理：
    ///       不在任何城市 zone → 直接退化（这条我们白拿）
    ///       带小麦建筑但不在白名单 → 摧毁+退化
    ///
    /// ═══ 本模块做法 ═══
    ///
    /// 不去动原版 AI（改 hasBuildingType 会误伤建造逻辑），
    /// 而是并行加一条自建造田路径：
    ///
    ///   每城每 5 秒推进一次：
    ///     ① 城市面积 = Σ zone.tiles_with_ground，耕地上限 = 面积 × 1/10
    ///     ② 未达上限时：优先整行/整列扩张某块已有田，否则新建 3×3
    ///     ③ 直接 terraformTop + addBuilding("wheat")
    ///     ④ 把我们的田喂进 calculated_farm_fields，避免被 decay 误删
    ///
    /// 原版风车路径完全保留，两者并存。
    /// ═══
    /// </summary>
    internal static class FarmPlotPlanner
    {
        // ═══════════ 参数 ═══════════

        /// <summary>耕地最小边长。</summary>
        public const int MIN_SIDE = 3;
        /// <summary>耕地最大边长（达到后不再向该方向扩张）。</summary>
        public const int MAX_SIDE = 8;
        /// <summary>耕地总面积上限 = 城市面积 × 此比例。</summary>
        public const float AREA_RATIO = 0.1f;
        /// <summary>游牧国家耕地上限 = 城市面积 ÷ 此值（1/50，需求15/B2）。</summary>
        public const int NOMAD_AREA_DIVISOR = 50;
        /// <summary>每座城的推进间隔（秒）。</summary>
        public const float STEP_INTERVAL = 5f;
        /// <summary>
        /// 2026-12-16 用户定：农田上限还要与人口挂钩 —— 每 1 个农夫可管 4 格田（居民 = 人口 − 战士）。
        /// 原版农夫配额是「每块田 1 个农夫、受剩余劳动力限制」；只看面积会让大城开出上千块田没人收。
        /// </summary>
        public const float FARM_TILES_PER_WORKER = 4f;

        /// <summary>单次扫描本城 zone 瓦片的上限（控制开销）。</summary>
        private const int SCAN_BUDGET = 1200;

        public static bool Enabled = true;

        // ═══════════ 数据 ═══════════

        internal sealed class Plot
        {
            public int x0, y0, w, h;
            /// <summary>经济田（每 4 块取 1 块）：不种麦，种非麦作物（见 EconFarmSystem）。</summary>
            public bool econ;
            public int Area { get { return w * h; } }
        }

        private static readonly Dictionary<long, List<Plot>> _plots = new Dictionary<long, List<Plot>>();
        private static readonly Dictionary<long, float> _next = new Dictionary<long, float>();
        private static readonly Dictionary<long, HashSet<WorldTile>> _own = new Dictionary<long, HashSet<WorldTile>>();
        private static readonly Dictionary<long, int> _cursor = new Dictionary<long, int>();
        private static readonly Dictionary<long, bool> _rebuilt = new Dictionary<long, bool>();
        // 2026-12-19：全部 own 格（供植被拦截快速判「这是田」——即使顶格被 revert 也能拦住）
        private static readonly HashSet<WorldTile> _ownAll = new HashSet<WorldTile>();
        // 2026-12-19：城 → 已尝试过「风车旁围田」的风车 id（每座风车只迁一次田）
        private static readonly Dictionary<long, long> _wmSeeded = new Dictionary<long, long>();

        private static readonly HashSet<WorldTile> _tempBusy = new HashSet<WorldTile>();
        private static int _feedCalls;
        private static int _plantLogs;

        // 诊断
        public static int Created, Grown, TotalTiles, Cities;

        public static void Reset()
        {
            _plots.Clear(); _next.Clear(); _own.Clear(); _cursor.Clear(); _rebuilt.Clear();
            _ownAll.Clear(); _wmSeeded.Clear();
            Created = Grown = TotalTiles = Cities = 0;
            _diagYear = int.MinValue;
            try { EconFarmSystem.Reset(); } catch { }
        }

        // ═══════════ 主循环 ═══════════

        public static void Tick()
        {
            if (!Enabled) return;

            try
            {
                if (World.world == null || World.world.cities == null) return;

                List<City> list = World.world.cities.list;
                if (list == null) return;

                try { DiagYearly(); } catch { }

                float now = Time.realtimeSinceStartup;
                Cities = 0;
                TotalTiles = 0;

                for (int i = 0; i < list.Count; i++)
                {
                    City c = list[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt()) continue; } catch { }
                    // 2026-12-20：流寇营寨不种田（BanditCamp 城种跳过耕地规划）
                    try { if (StateKindSystem.GetCityKind(c) == StateKind.BanditCamp) continue; } catch { }

                    Cities++;

                    float next;
                    if (_next.TryGetValue(c.getID(), out next) && now < next) continue;
                    _next[c.getID()] = now + STEP_INTERVAL;

                    Step(c);
                }

                try { EconFarmSystem.Tick(); } catch (Exception e) { ExtLog.Debug("EconFarm.Tick: " + e.Message); }
            }
            catch (Exception e)
            {
                ExtLog.Debug("FarmPlot.Tick: " + e.Message);
            }
        }

        private static void Step(City pCity)
        {
            List<Plot> plots = GetPlots(pCity);
            HashSet<WorldTile> own = GetOwn(pCity);

            if (!IsRebuilt(pCity)) Rebuild(pCity, plots, own);

            int cityArea = CityArea(pCity);
            if (cityArea <= 0) return;

            // ═══ 农田上限（按城市性质）═══
            //   农耕：城市面积 × 1/10（原有规则）
            //   游牧：城市面积 × 1/50（需求15 / B2）
            //   商业：城市面积 × 1/50（需求20）
            // 1/50 不设 3×3 的保底：面积太小的城，上限不足 9 格 → 就不开田。
            // 生产形态：商业/游牧/农耕 —— 殖民地按其 nature（农耕/游牧殖民地）
            StateKind cityKind = StateKindSystem.ProductionKind(pCity);
            bool sparse = cityKind == StateKind.Nomadic || cityKind == StateKind.Commercial;
            bool stronghold = cityKind == StateKind.Stronghold;

            int cap;
            if (sparse)
                cap = Mathf.FloorToInt(cityArea / NOMAD_AREA_DIVISOR);
            else
                cap = Mathf.Max(MIN_SIDE * MIN_SIDE, Mathf.FloorToInt(cityArea * AREA_RATIO));

            // 2026-12-16 用户定：上限 = min(面积上限, 居民 × 4) —— 4 田 / 农夫
            int pop = 0, war = 0;
            try { pop = pCity.getPopulationPeople(); } catch { }
            try { war = pCity.countWarriors(); } catch { }
            int workers = pop - war;
            if (workers < 0) workers = 0;
            int capByPop = Mathf.FloorToInt(workers * FARM_TILES_PER_WORKER);
            if (cap > capByPop) cap = capByPop;

            int used = 0;
            for (int i = 0; i < plots.Count; i++) used += plots[i].Area;

            // 2026-12-16：商业城 zone 还没收缩时先别铲田 —— 等 CommercialCitySystem 把外围 zone 划给邻城，
            //   田随 zone 走（不白铲）；收缩完只剩小面积时再按 1/50 上限裁。
            if (cityKind == StateKind.Commercial && HasExcessZones(pCity)) return;

            // ═══ 农田超限裁剪 ═══
            // 规则调整后，原本务农的城可能被改判为游牧/商业，地里还留着大片农田；
            // 2026-12-16 起农耕城也会因「人口×1.4」上限变化而裁剪。超过上限的部分铲掉（拆建筑 + 去顶层）。
            if (used > cap)
            {
                // 整块整块从队尾铲（保留前部 plot 的 econ 标记稳定；不整表重建，避免经济田集合每次裁剪都换一批）
                int trimmed = TrimExcess(pCity, own, cap, plots);
                if (trimmed > 0)
                {
                    string trimLabel = cityKind == StateKind.Nomadic ? "游牧"
                                     : cityKind == StateKind.Commercial ? "商业"
                                     : cityKind == StateKind.Stronghold ? "据点" : "农耕";
                    ExtLog.Info($"FarmTrim: [{pCity.name}] {trimLabel}农田 {used} 格 > 上限 {cap}（面积上限+人口×{FARM_TILES_PER_WORKER}）→ 铲除 {trimmed} 格");
                }
                return;
            }

            // ① 扩张已有田（2026-12-19：有风车时先长风车旁的田）
            Building wm = FindWindmill(pCity);
            List<int> growOrder = WindmillFirstOrder(plots, wm);
            for (int oi = 0; oi < growOrder.Count && used < cap; oi++)
            {
                Plot p = plots[growOrder[oi]];
                int before = p.Area;
                if (TryGrow(pCity, p, plots, own, cap - used))
                    used += p.Area - before;
            }

            // ② 新建一块（有风车 → TryCreate 里优先贴在风车 9 格内）
            if (used < cap) TryCreate(pCity, plots, own, cap - used);

            // ③ 2026-12-19：风车周围必须有田。
            //    城有风车但 9 格内田不足 9 格：有额度时 ② 已贴风车新开；已满额（used>=cap）时
            //    迁一块离风车最远的田到风车旁（每座风车只试一次，_wmSeeded 记风车 id）。
            if (wm != null)
            {
                long wmid = -1L; try { wmid = wm.getID(); } catch { }
                long done;
                bool tried = _wmSeeded.TryGetValue(pCity.getID(), out done) && done == wmid;
                if (!tried)
                {
                    _wmSeeded[pCity.getID()] = wmid;
                    if (NearWindmillTiles(own, wm) < 9 && used >= cap)
                    {
                        int farIdx = FarthestPlotIndex(plots, wm);
                        if (farIdx >= 0 && farIdx < plots.Count)
                        {
                            Plot far = plots[farIdx];
                            int area = far.Area;
                            RemovePlot(own, far);
                            plots.RemoveAt(farIdx);
                            bool made = TryCreateNearWindmill(pCity, plots, own);
                            int sumNow = 0; for (int i = 0; i < plots.Count; i++) sumNow += plots[i].Area;
                            used = sumNow;
                            if (made)
                                ExtLog.Info($"WindmillFarm: [{pCity.name}] 风车旁无田 → 迁走一块远离风车的田（{area} 格），在风车旁新开一块");
                        }
                    }
                }
            }

            // ④ 统计
            int sum = 0;
            for (int i = 0; i < plots.Count; i++) sum += plots[i].Area;
            TotalTiles += sum;
        }

        // ═══════════ 商业城 zone 是否还没收缩 ═══════════

        /// <summary>商业城当前 zone 是否仍超出其上限（半径 3.5 / 40 zone）→ 还没被 CommercialCitySystem 收缩。
        /// 此时先不铲田，等 zone 划给邻城时田随 zone 走。</summary>
        private static bool HasExcessZones(City pCity)
        {
            try
            {
                List<TileZone> zs = pCity.zones;
                if (zs == null || zs.Count == 0) return false;
                if (zs.Count > CommercialCitySystem.COMMERCIAL_ZONE_CAP) return true;

                // 近似中心：取离 zones 平均位置最近的 zone
                float ax = 0f, ay = 0f; int n = 0;
                for (int i = 0; i < zs.Count; i++)
                {
                    TileZone z = zs[i];
                    if (z == null) continue;
                    ax += z.x; ay += z.y; n++;
                }
                if (n == 0) return false;
                ax /= n; ay /= n;

                TileZone center = null; float best = float.MaxValue;
                for (int i = 0; i < zs.Count; i++)
                {
                    TileZone z = zs[i];
                    if (z == null) continue;
                    float d = Math.Abs(z.x - ax) + Math.Abs(z.y - ay);
                    if (d < best) { best = d; center = z; }
                }
                if (center == null) return false;

                float r = CommercialCitySystem.COMMERCIAL_ZONE_CAP_RADIUS;
                float r2 = r * r;
                for (int i = 0; i < zs.Count; i++)
                {
                    TileZone z = zs[i];
                    if (z == null) continue;
                    int dx = z.x - center.x;
                    int dy = z.y - center.y;
                    if (dx * dx + dy * dy > r2) return true;
                }
                return false;
            }
            catch { return false; }
        }

        // ═══════════ 诊断（每年一行 FoodDiag）═══════════

        private static int _diagYear = int.MinValue;

        private static void DiagYearly()
        {
            try
            {
                if (World.world == null || World.world.cities == null) return;
                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (year <= 0 || year == _diagYear) return;
                _diagYear = year;

                List<City> list = World.world.cities.list;
                if (list == null) return;

                int cities = 0, farms = 0, crops = 0, grown = 0, herd = 0, herdCities = 0;
                string maxFarmCity = "", maxGrownCity = "", maxHerdCity = "";
                int maxFarm = -1, maxGrown = -1, maxHerd = -1;

                for (int i = 0; i < list.Count; i++)
                {
                    City c = list[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive()) continue; } catch { continue; }
                    cities++;

                    HashSet<WorldTile> own;
                    int f = _own.TryGetValue(c.getID(), out own) ? own.Count : 0;
                    int g = 0;
                    try { if (c.calculated_grown_wheat != null) g = c.calculated_grown_wheat.Count; } catch { }
                    int cr = 0;
                    try { if (c.calculated_crops != null) cr = c.calculated_crops.Count; } catch { }
                    int h = 0;
                    try { h = LivestockSystem.CountLivestockForCity(c); } catch { }

                    farms += f; crops += cr; grown += g; herd += h;
                    if (h > 0) herdCities++;
                    if (f > maxFarm) { maxFarm = f; maxFarmCity = c.name; }
                    if (g > maxGrown) { maxGrown = g; maxGrownCity = c.name; }
                    if (h > maxHerd) { maxHerd = h; maxHerdCity = c.name; }
                }

                ExtLog.Info($"FoodDiag: {year} 年 城 {cities} | 田 {farms} 格（最多 [{maxFarmCity}] {maxFarm}）| 作物 {crops} 格 | 成熟未收 {grown} 格（最多 [{maxGrownCity}] {maxGrown}）| 牲畜 {herd} 头（有畜城 {herdCities}；最多 [{maxHerdCity}] {maxHerd}）| 适种加成 {EconFarmSystem.AffinityBonus}、矿城加成 {EconFarmSystem.MiningBonus} | 列传事迹 {ZongFaZhiExt.Chronicle.Ext1Chronicle.DeedsRecorded} 条");
            }
            catch { }
        }

        // ═══════════ 城市面积 ═══════════

        /// <summary>城市面积 = 所有 zone 的陆地格数合计。</summary>
        private static int CityArea(City pCity)
        {
            try
            {
                List<TileZone> zones = pCity.zones;
                if (zones == null) return 0;

                int sum = 0;
                for (int i = 0; i < zones.Count; i++)
                {
                    TileZone z = zones[i];
                    if (z == null) continue;
                    sum += z.tiles_with_ground;
                }
                return sum;
            }
            catch { return 0; }
        }

        // ═══════════ 游牧铲田（B2） ═══════════

        /// <summary>
        /// 游牧农田超限时铲除多余耕地（保留 pCap 格）。
        ///
        /// 做法与原版 updateFarmDecay 一致：
        ///   有小麦建筑 → startDestroyBuilding()
        ///   MapAction.decreaseTile(tile, false, "flash")  → 去掉顶层 field，露出原地形
        /// </summary>
        private static int TrimExcess(City pCity, HashSet<WorldTile> pOwn, int pCap, List<Plot> pPlots)
        {
            int removed = 0;

            try
            {
                if (pPlots == null || pPlots.Count == 0) return 0;

                int total = 0;
                for (int i = 0; i < pPlots.Count; i++) total += pPlots[i].Area;
                int over = total - pCap;
                if (over <= 0) return 0;

                WorldTile[,] map = World.world != null ? World.world.tiles_map : null;
                if (map == null) return 0;
                int mw = map.GetLength(0), mh = map.GetLength(1);

                // 从队尾整块铲：不重建 plots/own → 存活 plot 的 econ 标记不变（经济田不会每次裁剪都换一批）
                while (over > 0 && pPlots.Count > 0)
                {
                    Plot p = pPlots[pPlots.Count - 1];
                    pPlots.RemoveAt(pPlots.Count - 1);

                    for (int x = p.x0; x < p.x0 + p.w; x++)
                        for (int y = p.y0; y < p.y0 + p.h; y++)
                        {
                            if (x < 0 || y < 0 || x >= mw || y >= mh) continue;
                            WorldTile t = map[x, y];
                            if (t == null) continue;

                            try
                            {
                                if (t.hasBuilding())
                                {
                                    try { EconFarmSystem.ForgetField(t); } catch { }   // 先忘掉经济作物登记，让建筑能正常拆
                                    try { t.building.startDestroyBuilding(); } catch { }
                                }
                                if (t.Type != null && t.Type.farm_field)
                                {
                                    MapAction.decreaseTile(t, false, "flash");
                                    removed++;
                                }
                                if (pOwn != null) pOwn.Remove(t);
                                _ownAll.Remove(t);
                            }
                            catch { }
                        }

                    over -= p.Area;
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("FarmTrim.TrimExcess: " + e.Message);
            }

            return removed;
        }

        // ═══════════ 扩张 ═══════════

        /// <summary>
        /// 尝试把一块田整行/整列扩张一格（保持矩形）。
        ///
        /// 四个方向依次尝试：右、下、左、上。
        /// 新边长不得超过 MAX_SIDE，新增格数不得超过剩余额度，且所有新格必须合法。
        /// </summary>
        private static bool TryGrow(City pCity, Plot p, List<Plot> plots,
                                    HashSet<WorldTile> own, int budget)
        {
            try
            {
                if (budget <= 0) return false;

                // 向右扩一列：新列高 = p.h
                if (p.w < MAX_SIDE && p.h <= budget)
                {
                    if (TryApplyEdge(pCity, p, plots, own, p.x0 + p.w, p.y0, p.h, true))
                        return true;
                }
                // 向下扩一行：新行宽 = p.w
                if (p.h < MAX_SIDE && p.w <= budget)
                {
                    if (TryApplyEdge(pCity, p, plots, own, p.x0, p.y0 + p.h, p.w, false))
                        return true;
                }
                // 向左扩一列
                if (p.w < MAX_SIDE && p.h <= budget)
                {
                    if (TryApplyEdge(pCity, p, plots, own, p.x0 - 1, p.y0, p.h, true))
                    {
                        p.x0 -= 1;
                        return true;
                    }
                }
                // 向上扩一行
                if (p.h < MAX_SIDE && p.w <= budget)
                {
                    if (TryApplyEdge(pCity, p, plots, own, p.x0, p.y0 - 1, p.w, false))
                    {
                        p.y0 -= 1;
                        return true;
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("FarmPlot.TryGrow: " + e.Message);
            }
            return false;
        }

        /// <summary>
        /// 铺设一条边：从 (pX,pY) 起，pVertical 时沿 y 向下 pLen 格，否则沿 x 向右 pLen 格。
        /// 全部合法才铺，否则一格都不动（保证矩形完整）。
        /// </summary>
        private static bool TryApplyEdge(City pCity, Plot p, List<Plot> plots, HashSet<WorldTile> own,
                                         int pX, int pY, int pLen, bool pVertical)
        {
            WorldTile[,] map = World.world != null ? World.world.tiles_map : null;
            if (map == null) return false;

            int w = map.GetLength(0);
            int h = map.GetLength(1);

            // 先全部校验
            for (int i = 0; i < pLen; i++)
            {
                int x = pVertical ? pX : pX + i;
                int y = pVertical ? pY + i : pY;
                if (x < 0 || y < 0 || x >= w || y >= h) return false;

                WorldTile t = map[x, y];
                if (!IsUsable(pCity, t, plots, own)) return false;
            }

            // 再铺设
            int grown = 0;
            for (int i = 0; i < pLen; i++)
            {
                int x = pVertical ? pX : pX + i;
                int y = pVertical ? pY + i : pY;
                if (MakeFarm(pCity, map[x, y], own, p.econ)) grown++;
            }

            if (grown == 0) return false;

            // 2026-12-18 修：竖直边 = 新增一列 → 宽+1；水平边 = 新增一行 → 高+1。
            // （原来写反：竖直边 h+1、水平边 w+1 → 矩形与实际田格错位 → 实际田格落到 plot 外
            //   被农夫当普通田种麦 / rect 内混入未造格 → 清理经济田上的麦子 反复）
            if (pVertical) p.w += 1;
            else p.h += 1;

            Grown++;
            return true;
        }

        // ═══════════ 新建 ═══════════

        private static bool TryCreate(City pCity, List<Plot> plots, HashSet<WorldTile> own, int budget)
        {
            try
            {
                if (budget < MIN_SIDE * MIN_SIDE) return false;

                WorldTile[,] map = World.world != null ? World.world.tiles_map : null;
                if (map == null) return false;

                List<TileZone> zones = pCity.zones;
                if (zones == null || zones.Count == 0) return false;

                // 2026-12-19：有风车 → 先贴着风车 9 格内找地（风车周围要有农田）
                if (TryCreateNearWindmill(pCity, plots, own)) return true;

                long id = pCity.getID();
                int cursor;
                _cursor.TryGetValue(id, out cursor);

                int scanned = 0;
                int total = 0;
                for (int zi = 0; zi < zones.Count; zi++)
                {
                    TileZone z = zones[zi];
                    if (z == null || z.tiles == null) continue;
                    total += z.tiles.Length;
                }
                if (total <= 0) return false;
                if (cursor >= total) cursor = 0;

                int idx = 0;
                for (int zi = 0; zi < zones.Count && scanned < SCAN_BUDGET; zi++)
                {
                    TileZone z = zones[zi];
                    if (z == null || z.tiles == null) continue;

                    for (int ti = 0; ti < z.tiles.Length && scanned < SCAN_BUDGET; ti++, idx++)
                    {
                        if (idx < cursor) continue;
                        scanned++;

                        WorldTile t = z.tiles[ti];
                        if (t == null) continue;

                        if (TryPlaceSquare(map, pCity, t.x, t.y, plots, own))
                        {
                            _cursor[id] = idx;
                            return true;
                        }
                    }
                }

                _cursor[id] = 0;
                return false;
            }
            catch (Exception e)
            {
                ExtLog.Debug("FarmPlot.TryCreate: " + e.Message);
                return false;
            }
        }

        /// <summary>以 (pX,pY) 为左上角试铺 MIN_SIDE × MIN_SIDE。</summary>
        private static bool TryPlaceSquare(WorldTile[,] pMap, City pCity, int pX, int pY,
                                           List<Plot> plots, HashSet<WorldTile> own)
        {
            int w = pMap.GetLength(0);
            int h = pMap.GetLength(1);

            if (pX < 0 || pY < 0 || pX + MIN_SIDE > w || pY + MIN_SIDE > h) return false;

            for (int dx = 0; dx < MIN_SIDE; dx++)
                for (int dy = 0; dy < MIN_SIDE; dy++)
                    if (!IsUsable(pCity, pMap[pX + dx, pY + dy], plots, own)) return false;

            // 经济田：农耕/游牧 每 4 块取 1 块；商业城/据点 每 2 块取 1 块（一半）
            int econEvery = EconFarmSystem.EconEveryFor(pCity);
            bool econ = (plots.Count % econEvery == econEvery - 1);

            int made = 0;
            for (int dx = 0; dx < MIN_SIDE; dx++)
                for (int dy = 0; dy < MIN_SIDE; dy++)
                    if (MakeFarm(pCity, pMap[pX + dx, pY + dy], own, econ)) made++;

            if (made == 0) return false;

            plots.Add(new Plot { x0 = pX, y0 = pY, w = MIN_SIDE, h = MIN_SIDE, econ = econ });
            Created++;
            return true;
        }

        // ═══════════ 合法性 ═══════════

        /// <summary>
        /// 该格能否成为（或已经是）我们这块田的一部分。
        ///
        /// 必须：本城 zone 内、不在任何已有 plot 里、
        ///       且要么已是耕地，要么可耕地形且没有建筑。
        /// </summary>
        private static bool IsUsable(City pCity, WorldTile pTile, List<Plot> pPlots, HashSet<WorldTile> pOwn)
        {
            if (pTile == null) return false;

            try
            {
                TileZone z = pTile.zone;
                if (z == null || z.city != pCity) return false;      // 必须在本城辖区内

                if (pOwn != null && pOwn.Contains(pTile)) return false;   // 已被我们占用

                // 落在任何 plot 的矩形范围内也不行（防止重叠记账）
                if (pPlots != null)
                {
                    for (int i = 0; i < pPlots.Count; i++)
                    {
                        Plot p = pPlots[i];
                        if (pTile.x >= p.x0 && pTile.x < p.x0 + p.w &&
                            pTile.y >= p.y0 && pTile.y < p.y0 + p.h) return false;
                    }
                }

                TileTypeBase type = pTile.Type;
                if (type == null) return false;

                // 已是耕地：只接管「空格」；带建筑的（原版麦田/带野植被的田）不吞
                // （否则新田会把原版风车麦田/野植被格吸进来 → 经济田反复清麦/清野草）
                if (type.farm_field) return !pTile.hasBuilding();
                if (!type.can_be_farm) return false;       // 不可耕地形
                if (pTile.hasBuilding()) return false;     // 有建筑，让开

                return true;
            }
            catch { return false; }
        }

        // ═══════════ 造田 ═══════════

        /// <summary>把一格变成耕地并种上小麦。</summary>
        private static bool MakeFarm(City pCity, WorldTile pTile, HashSet<WorldTile> pOwn, bool pEcon = false)
        {
            if (pTile == null) return false;

            try
            {
                bool changed = false;

                if (pTile.Type != TopTileLibrary.field)
                {
                    MapAction.terraformTop(pTile, TopTileLibrary.field, false);
                    changed = true;
                }

                try
                {
                    if (!pTile.hasBuilding() && World.world != null && World.world.buildings != null)
                    {
                        if (pEcon)
                        {
                            // 经济田：只铺耕地，不种麦 —— 由采集工按「产物最贵」种经济作物
                            changed = true;
                            if (_plantLogs < 6)
                            {
                                _plantLogs++;
                                ExtLog.Info($"FarmPlant: [{pCity.name}] ({pTile.x},{pTile.y}) 经济田（待采集工种植）");
                            }
                        }
                        else
                        {
                            Building b = World.world.buildings.addBuilding("wheat", pTile, false, false, BuildPlacingType.New);
                            changed = true;

                            if (_plantLogs < 6)
                            {
                                _plantLogs++;
                                ExtLog.Info($"FarmPlant: [{pCity.name}] ({pTile.x},{pTile.y}) addBuilding → {(b != null ? "ok" : "null")}");
                            }
                        }
                    }
                }
                catch (Exception pe)
                {
                    if (_plantLogs < 6)
                    {
                        _plantLogs++;
                        ExtLog.Warn("FarmPlant 异常: " + pe.Message);
                    }
                }

                if (pOwn != null) pOwn.Add(pTile);
                _ownAll.Add(pTile);

                // ★ 造田当场就登记白名单。
                //
                // updateFarmDecay 每 tick 都在扫，而 CityBehCheckFarms.check 的
                // Postfix 补给有间隔——中间这段空窗期里，带小麦的耕地会被当成
                // 「不在白名单」直接摧毁 + 退化。所以这里立刻喂一遍。
                RegisterNow(pCity, pTile);

                return changed;
            }
            catch (Exception e)
            {
                ExtLog.Debug("FarmPlot.MakeFarm: " + e.Message);
                return false;
            }
        }

        // ═══════════ 白名单补给 ═══════════

        /// <summary>
        /// 把本城所有耕地喂进 `calculated_farm_fields`。
        ///
        /// `updateFarmDecay` 用这个容器判断耕地是否合法：
        /// 不在里面的「带小麦建筑的耕地」会被摧毁并退化。
        /// 所以每次 `CityBehCheckFarms.check` 之后都要补一遍。
        ///
        /// 只喂 farm_fields（保护），**不喂** calculated_place_for_farms（扩张池），
        /// 否则原版农夫会在我们的田边上继续乱扩，破坏 8×8 上限。
        /// </summary>
        public static void FeedWhitelist(City pCity)
        {
            if (!Enabled || pCity == null) return;

            try
            {
                WorldTileContainer box = pCity.calculated_farm_fields;
                WorldTileContainer crops = pCity.calculated_crops;
                WorldTileContainer grown = pCity.calculated_grown_wheat;

                if (box == null) return;

                HashSet<WorldTile> own = GetOwn(pCity);
                if (own.Count == 0) return;

                foreach (WorldTile t in own)
                {
                    if (t == null) continue;
                    if (t.Type == null || !t.Type.farm_field) continue;

                    try { box.Add(t); } catch { }

                    // 顺带补给「作物 / 成熟小麦」两个容器。
                    //
                    // 没有风车时，CityBehCheckFarms.behFindTileForFarm 会直接返回，
                    // 这两个容器永远为空 → BehFindWheat 找不到可收的麦子
                    // → 光种不收。
                    try
                    {
                        if (t.hasBuilding() && t.building != null && t.building.asset != null
                            && t.building.asset.wheat)
                        {
                            if (crops != null) crops.Add(t);

                            Wheat w = t.building.component_wheat;
                            if (w != null && w.isMaxLevel() && grown != null)
                                grown.Add(t);
                        }
                    }
                    catch { }
                }

                // ★ 关键：ObjectContainer.Add 只写进 _to_add；get_Count / GetEnumerator 只看 _hashSet。
                //   CityBehCheckFarms.check 每帧开头会 Clear（连 _to_add 一起清）→ 不主动 checkAddRemove 的话
                //   我们塞进 crops / grown 的格子永远进不了 _hashSet：
                //     · BehFindWheat 直接遍历 calculated_grown_wheat（看 _hashSet）→ 找不到成熟麦 → 光种不收
                //     · FoodDiag 的「成熟未收」也恒为 0
                //   这里 Add 完立刻 checkAddRemove，把 _to_add 并进 _hashSet（hashSet 空时是 O(1) 交换）。
                try { box.checkAddRemove(); } catch { }
                try { if (crops != null) crops.checkAddRemove(); } catch { }
                try { if (grown != null) grown.checkAddRemove(); } catch { }

                // 诊断（前几次打印；此时 Count 已是 _hashSet 里的真实数）
                _feedCalls++;
                if (_feedCalls <= 12)
                {
                    int cropN = crops != null ? crops.Count : 0;
                    int grownN = grown != null ? grown.Count : 0;
                    ExtLog.Info($"FarmFeed: [{pCity.name}] 田 {own.Count} 格，作物 {cropN}，成熟 {grownN}");
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("FarmPlot.FeedWhitelist: " + e.Message);
            }
        }

        /// <summary>该城是否有我们造的田（供农夫门槛判断）。</summary>
        public static bool HasFarm(City pCity)
        {
            if (pCity == null) return false;
            HashSet<WorldTile> own;
            return _own.TryGetValue(pCity.getID(), out own) && own.Count > 0;
        }

        /// <summary>把单格立刻登记进白名单 / 作物 / 成熟列表。</summary>
        private static void RegisterNow(City pCity, WorldTile pTile)
        {
            if (pCity == null || pTile == null) return;

            try
            {
                WorldTileContainer box = pCity.calculated_farm_fields;
                if (box != null) box.Add(pTile);

                if (pTile.hasBuilding() && pTile.building != null && pTile.building.asset != null
                    && pTile.building.asset.wheat)
                {
                    WorldTileContainer crops = pCity.calculated_crops;
                    if (crops != null) crops.Add(pTile);

                    Wheat w = pTile.building.component_wheat;
                    if (w != null && w.isMaxLevel())
                    {
                        WorldTileContainer grown = pCity.calculated_grown_wheat;
                        if (grown != null) grown.Add(pTile);
                    }
                }

                // 立刻并进 _hashSet（理由同 FeedWhitelist）
                try { if (box != null) box.checkAddRemove(); } catch { }
                try { if (pCity.calculated_crops != null) pCity.calculated_crops.checkAddRemove(); } catch { }
                try { if (pCity.calculated_grown_wheat != null) pCity.calculated_grown_wheat.checkAddRemove(); } catch { }
            }
            catch { }
        }

        // ═══════════ 回填：从已有耕地反推矩形 ═══════════

        /// <summary>
        /// 首次处理某城时，扫描它辖区内既有的耕地：
        ///   · 全部登记进白名单（保护原版风车农场不被误删）
        ///   · 顺带反推出矩形，作为我们后续扩张的起点
        /// </summary>
        private static void Rebuild(City pCity, List<Plot> plots, HashSet<WorldTile> own)
        {
            _rebuilt[pCity.getID()] = true;

            try
            {
                List<TileZone> zones = pCity.zones;
                if (zones == null) return;

                var grid = new HashSet<WorldTile>();
                int budget = 20000;

                for (int zi = 0; zi < zones.Count && budget > 0; zi++)
                {
                    TileZone z = zones[zi];
                    if (z == null || z.tiles == null) continue;

                    for (int ti = 0; ti < z.tiles.Length && budget > 0; ti++, budget--)
                    {
                        WorldTile t = z.tiles[ti];
                        if (t == null) continue;
                        TileTypeBase type = t.Type;
                        if (type == null || !type.farm_field) continue;
                        grid.Add(t);
                        own.Add(t);
                        _ownAll.Add(t);
                    }
                }

                if (grid.Count == 0) return;

                // 贪心切矩形：从每个未归属的耕地出发，先向右扩，再向下扩
                var taken = new HashSet<WorldTile>();
                foreach (WorldTile seed in grid)
                {
                    if (taken.Contains(seed)) continue;

                    int x0 = seed.x, y0 = seed.y;
                    int w = 0;
                    while (w < MAX_SIDE)
                    {
                        WorldTile t = TileAt(x0 + w, y0);
                        if (t == null || !grid.Contains(t) || taken.Contains(t)) break;
                        w++;
                    }
                    if (w <= 0) continue;

                    int h = 1;
                    while (h < MAX_SIDE)
                    {
                        bool rowOk = true;
                        for (int dx = 0; dx < w; dx++)
                        {
                            WorldTile t = TileAt(x0 + dx, y0 + h);
                            if (t == null || !grid.Contains(t) || taken.Contains(t)) { rowOk = false; break; }
                        }
                        if (!rowOk) break;
                        h++;
                    }

                    for (int dx = 0; dx < w; dx++)
                        for (int dy = 0; dy < h; dy++)
                        {
                            WorldTile t = TileAt(x0 + dx, y0 + dy);
                            if (t != null) taken.Add(t);
                        }

                    plots.Add(new Plot { x0 = x0, y0 = y0, w = w, h = h });
                }

                // 经济田：按 x0,y0 排序后取（保证读档重建后一致）；农耕/游牧每 4 块 1 块，商业城/据点每 2 块 1 块
                int econEvery2 = EconFarmSystem.EconEveryFor(pCity);
                plots.Sort((a, b) => a.x0 != b.x0 ? a.x0.CompareTo(b.x0) : a.y0.CompareTo(b.y0));
                for (int i = 0; i < plots.Count; i++)
                    plots[i].econ = (i % econEvery2 == econEvery2 - 1);
            }
            catch (Exception e)
            {
                ExtLog.Debug("FarmPlot.Rebuild: " + e.Message);
            }
        }

        private static bool IsRebuilt(City pCity)
        {
            bool v;
            return _rebuilt.TryGetValue(pCity.getID(), out v) && v;
        }

        private static WorldTile TileAt(int pX, int pY)
        {
            try
            {
                WorldTile[,] map = World.world.tiles_map;
                if (map == null) return null;
                if (pX < 0 || pY < 0 || pX >= map.GetLength(0) || pY >= map.GetLength(1)) return null;
                return map[pX, pY];
            }
            catch { return null; }
        }

        // ═══════════ 风车围田（2026-12-19）═══════════

        private static Building FindWindmill(City pCity)
        {
            try
            {
                var bs = pCity.buildings;
                if (bs == null) return null;
                for (int i = 0; i < bs.Count; i++)
                {
                    Building b = bs[i];
                    if (b == null || b.asset == null || b.data == null) continue;
                    if (b.asset.type == "type_windmill") return b;
                }
            }
            catch { }
            return null;
        }

        private static bool WindmillCenter(Building pWm, out int px, out int py)
        {
            px = py = 0;
            try
            {
                WorldTile t = pWm.current_tile;
                if (t != null) { px = t.x; py = t.y; return true; }
            }
            catch { }
            return false;
        }

        private static int NearWindmillTiles(HashSet<WorldTile> pOwn, Building pWm)
        {
            int wx, wy;
            if (pOwn == null || !WindmillCenter(pWm, out wx, out wy)) return 0;
            int n = 0;
            foreach (WorldTile t in pOwn)
            {
                if (t == null) continue;
                if (Math.Abs(t.x - wx) <= 9 && Math.Abs(t.y - wy) <= 9) n++;
            }
            return n;
        }

        private static bool PlotNearWindmill(Plot p, int wx, int wy)
        {
            return p != null && p.x0 <= wx + 9 && p.x0 + p.w - 1 >= wx - 9
                && p.y0 <= wy + 9 && p.y0 + p.h - 1 >= wy - 9;
        }

        private static List<int> WindmillFirstOrder(List<Plot> pPlots, Building pWm)
        {
            List<int> order = new List<int>();
            for (int i = 0; i < pPlots.Count; i++) order.Add(i);
            int wx, wy;
            if (pWm != null && WindmillCenter(pWm, out wx, out wy))
                order.Sort((a, b) =>
                {
                    bool na = PlotNearWindmill(pPlots[a], wx, wy);
                    bool nb = PlotNearWindmill(pPlots[b], wx, wy);
                    if (na != nb) return na ? -1 : 1;
                    return a.CompareTo(b);
                });
            return order;
        }

        private static int FarthestPlotIndex(List<Plot> pPlots, Building pWm)
        {
            int wx, wy;
            if (!WindmillCenter(pWm, out wx, out wy)) return -1;
            int best = -1, bestD = -1;
            for (int i = 0; i < pPlots.Count; i++)
            {
                Plot p = pPlots[i];
                if (p == null) continue;
                if (PlotNearWindmill(p, wx, wy)) continue;   // 风车旁的田不动
                int cx = p.x0 + p.w / 2, cy = p.y0 + p.h / 2;
                int d = Math.Abs(cx - wx) + Math.Abs(cy - wy);
                if (d > bestD) { bestD = d; best = i; }
            }
            return best;
        }

        /// <summary>拆掉一块田（逐个建筑拆 + 去 field 顶层 + 从 own 摘掉）。</summary>
        private static void RemovePlot(HashSet<WorldTile> pOwn, Plot p)
        {
            try
            {
                WorldTile[,] map = World.world != null ? World.world.tiles_map : null;
                if (map == null || p == null) return;
                int mw = map.GetLength(0), mh = map.GetLength(1);
                for (int x = p.x0; x < p.x0 + p.w; x++)
                    for (int y = p.y0; y < p.y0 + p.h; y++)
                    {
                        if (x < 0 || y < 0 || x >= mw || y >= mh) continue;
                        WorldTile t = map[x, y];
                        if (t == null) continue;
                        try
                        {
                            if (t.hasBuilding())
                            {
                                try { EconFarmSystem.ForgetField(t); } catch { }
                                try { t.building.startDestroyBuilding(); } catch { }
                            }
                            if (t.Type != null && t.Type.farm_field) MapAction.decreaseTile(t, false, "flash");
                            if (pOwn != null) pOwn.Remove(t);
                            _ownAll.Remove(t);
                        }
                        catch { }
                    }
            }
            catch (Exception e) { ExtLog.Debug("FarmPlot.RemovePlot: " + e.Message); }
        }

        /// <summary>在风车 9 格内找一块 3×3（整块都在 9 格内，离风车近的优先）新建。2026-12-19。</summary>
        private static bool TryCreateNearWindmill(City pCity, List<Plot> pPlots, HashSet<WorldTile> pOwn)
        {
            try
            {
                WorldTile[,] map = World.world != null ? World.world.tiles_map : null;
                if (map == null || pCity == null) return false;
                var bs = pCity.buildings;
                if (bs == null) return false;
                int mapW = map.GetLength(0), mapH = map.GetLength(1);
                for (int bi = 0; bi < bs.Count; bi++)
                {
                    Building b = bs[bi];
                    if (b == null || b.asset == null || b.data == null) continue;
                    if (b.asset.type != "type_windmill") continue;
                    int wx, wy;
                    if (!WindmillCenter(b, out wx, out wy)) continue;

                    int x0min = wx - 9, x0max = wx + 9 - (MIN_SIDE - 1);
                    int y0min = wy - 9, y0max = wy + 9 - (MIN_SIDE - 1);
                    if (x0min < 0) x0min = 0;
                    if (y0min < 0) y0min = 0;
                    if (x0max > mapW - MIN_SIDE) x0max = mapW - MIN_SIDE;
                    if (y0max > mapH - MIN_SIDE) y0max = mapH - MIN_SIDE;
                    if (x0max < x0min || y0max < y0min) continue;

                    List<int[]> cand = new List<int[]>();
                    for (int x0 = x0min; x0 <= x0max; x0++)
                        for (int y0 = y0min; y0 <= y0max; y0++)
                        {
                            int cx = x0 + MIN_SIDE / 2, cy = y0 + MIN_SIDE / 2;
                            cand.Add(new int[] { x0, y0, Math.Abs(cx - wx) + Math.Abs(cy - wy) });
                        }
                    cand.Sort((u, v) => u[2] != v[2] ? u[2].CompareTo(v[2])
                        : (u[1] != v[1] ? u[1].CompareTo(v[1]) : u[0].CompareTo(v[0])));
                    for (int i = 0; i < cand.Count; i++)
                        if (TryPlaceSquare(map, pCity, cand[i][0], cand[i][1], pPlots, pOwn)) return true;
                }
            }
            catch (Exception e) { ExtLog.Debug("FarmPlot.TryCreateNearWindmill: " + e.Message); }
            return false;
        }

        /// <summary>2026-12-19：该格是否属于任一城的田（own）——植被不得落在上面（即便顶格暂时不是 farm_field）。</summary>
        internal static bool IsOwnTile(WorldTile pTile)
        {
            if (pTile == null) return false;
            return _ownAll.Contains(pTile);
        }

        // ═══════════ 容器 ═══════════

        private static List<Plot> GetPlots(City pCity)
        {
            long id = pCity.getID();
            List<Plot> v;
            if (!_plots.TryGetValue(id, out v))
            {
                v = new List<Plot>();
                _plots[id] = v;
            }
            return v;
        }

        private static HashSet<WorldTile> GetOwn(City pCity)
        {
            long id = pCity.getID();
            HashSet<WorldTile> v;
            if (!_own.TryGetValue(id, out v))
            {
                v = new HashSet<WorldTile>();
                _own[id] = v;
            }
            return v;
        }

        /// <summary>统计信息（调试用）。</summary>
        // ═══════════ 经济田辅助（供 EconFarmSystem 调用）═══════════

        internal static List<Plot> GetPlotsInternal(City pCity)
        {
            return GetPlots(pCity);
        }

        internal static HashSet<WorldTile> GetOwnInternal(City pCity)
        {
            return GetOwn(pCity);
        }

        /// <summary>该格是否属于本城的「经济田」矩形（我们田里每 4 块 1 块）。</summary>
        internal static bool IsEconTile(City pCity, WorldTile pTile)
        {
            return FindEconPlot(pCity, pTile) != null;
        }

        internal static Plot FindEconPlot(City pCity, WorldTile pTile)
        {
            if (pCity == null || pTile == null) return null;
            try
            {
                List<Plot> plots = GetPlots(pCity);
                for (int i = 0; i < plots.Count; i++)
                {
                    Plot p = plots[i];
                    if (!p.econ) continue;
                    if (pTile.x >= p.x0 && pTile.x < p.x0 + p.w && pTile.y >= p.y0 && pTile.y < p.y0 + p.h) return p;
                }
            }
            catch { }
            return null;
        }

        public static string Stat()
        {
            int plots = 0;
            foreach (var kv in _plots) plots += kv.Value.Count;
            return $"城 {Cities} 座，地块 {plots} 块，耕地 {TotalTiles} 格，新建 {Created}，扩张 {Grown}";
        }
    }
}
