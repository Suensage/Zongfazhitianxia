using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ai.behaviours;
using ZongFaZhiExt.Economy;
using ZongFaZhiExt.States;

namespace ZongFaZhiExt.Farms
{
    /// <summary>
    /// 经济田（田里不只种麦子）。
    ///
    /// 规则（2026-12-17 用户定）：
    ///   · 我们规划的矩形田：每 4 块取 1 块作「经济田」（1/4；FarmPlotPlanner 标 econ）；
    ///     商业城/据点：每 2 块取 1 块（一半经济田）；
    ///   · 经济田不种麦，种非麦作物（先不做树）：宝石植株 crystal_plant、浆果丛 fruit_bush、其它 1×1/3×2 植被；
    ///   · 种植由**采集工**完成：给 gatherer_bushes/herbs/honey 的 ActorJob tasks 头部插入原版
    ///     `farmer_plant_crops` 任务；用 prefix 接管 `BehFindFarmField`（采集工→找待种经济田）
    ///     与 `BehPlantCrops`（经济田→扣产物+放经济作物）；
    ///   · 种植成本：**每株消耗 1 个该作物产物**（berries/gems/candy/…，从城粮仓扣；2026-12-17 由 2 改 1）；
    ///   · 每次收获**每株**：1/5 概率需要重新种植；4/5 自动续种
    ///     （浆果丛原版 90s 自愈；宝石植株/植被由本系统 90s 后自动补回，不扣产物）；
    ///   · 空经济田：**优先种产物最贵的**作物（Crops 按 Value 降序；整块田成本付得起才种）；
    ///   · 农田上的浆果丛**不会毁丛**：prefix `Building.startDestroyBuilding` 拦掉原版 20% 毁丛；
    ///     只有我们的 1/5 命中时才放行销毁 → 田空出待补种；
    ///   · 采集工人数上限 = 农夫/4（至少 2，采果+采药+采蜜合计；农夫数按田数 farms_total 算）；
    ///     商业城/据点：采集工 = 农夫一样多（= farms_total，至少 2）；
    ///   · 原版农夫不抢经济田：`canRemoveForFarms` prefix + `BehFindFarmField` 跳过经济田。
    /// </summary>
    internal static class EconFarmSystem
    {
        public static bool Enabled = true;

        // ── 参数 ──
        /// <summary>每几块田取 1 块作经济田（默认 1/4；商业城/据点 1/2，见 EconEveryFor）。</summary>
        public const int ECON_EVERY = 4;
        /// <summary>每株种植成本（旧默认；2026-12-17 起各作物统一 Cost=1，以 CropDef.Cost 为准）。</summary>
        public const int COST_PER_PLANT = 1;
        /// <summary>每次收获每株「需要重新种植」的概率（1/5）。</summary>
        public const float REPLANT_CHANCE = 0.2f;
        /// <summary>4/5 自动续种的延迟（秒；与原版果丛再生 90s 一致）。</summary>
        public const float REGROW_DELAY = 360f;   // 2026-12-18 半夜：经济作物续种延迟 ×4（90→360s）
        public const string TaskPlant = "farmer_plant_crops";

        // ── 作物表（按 Value 降序 = "产物最贵"）──
        internal sealed class CropDef
        {
            public string AssetId;      // 建筑 asset
            public string ProduceId;    // 产物 / 种植成本资源
            public int FootW, FootH;    // 占地（1×1 / 3×2）
            public int Value;           // 静态价值（旧排序/同利润时的兜底）
            public int Cost;            // 每株种植消耗（该作物产物数量；现统一 1）
            public string[] YieldIds;   // 实际产出（asset id）——A1 预期收益用
            public int[] YieldAmts;     // 各产出数量
        }

        private static readonly CropDef[] Crops =
        {
            // 宝石植株：gems1 + crystal_salt1 + common_metals2；占 1×1
            new CropDef { AssetId = "crystal_plant",   ProduceId = "gems",           FootW = 1, FootH = 1, Value = 16, Cost = 1,
                          YieldIds = new[] { "gems", "crystal_salt", "common_metals" }, YieldAmts = new[] { 1, 1, 2 } },
            // 浆果丛：berries×3；占 3×2（原版 fundament 未改，继承 $resource$）
            new CropDef { AssetId = "fruit_bush",      ProduceId = "berries",        FootW = 3, FootH = 2, Value = 3, Cost = 1,
                          YieldIds = new[] { "berries" }, YieldAmts = new[] { 3 } },
            new CropDef { AssetId = "candy_plant",     ProduceId = "candy",          FootW = 3, FootH = 2, Value = 2, Cost = 1,
                          YieldIds = new[] { "candy" }, YieldAmts = new[] { 1 } },
            new CropDef { AssetId = "desert_plant",    ProduceId = "desert_berries", FootW = 1, FootH = 1, Value = 2, Cost = 1,
                          YieldIds = new[] { "desert_berries" }, YieldAmts = new[] { 1 } },
            // 雪瓜：herbs1 + snow_cucumbers1（克隆继承 herbs）
            new CropDef { AssetId = "snow_plant",      ProduceId = "snow_cucumbers", FootW = 1, FootH = 1, Value = 2, Cost = 1,
                          YieldIds = new[] { "herbs", "snow_cucumbers" }, YieldAmts = new[] { 1, 1 } },
            new CropDef { AssetId = "corrupted_plant", ProduceId = "evil_beets",     FootW = 1, FootH = 1, Value = 2, Cost = 1,
                          YieldIds = new[] { "evil_beets" }, YieldAmts = new[] { 1 } },
            new CropDef { AssetId = "flame_flower",    ProduceId = "peppers",        FootW = 1, FootH = 1, Value = 2, Cost = 1,
                          YieldIds = new[] { "peppers" }, YieldAmts = new[] { 1 } },
            new CropDef { AssetId = "green_herb",      ProduceId = "herbs",          FootW = 1, FootH = 1, Value = 1, Cost = 1,
                          YieldIds = new[] { "herbs" }, YieldAmts = new[] { 1 } },
            new CropDef { AssetId = "mushroom_red",    ProduceId = "mushrooms",      FootW = 3, FootH = 2, Value = 1, Cost = 1,
                          YieldIds = new[] { "mushrooms" }, YieldAmts = new[] { 1 } },
        };

        private sealed class RegrowInfo { public string CropId; public float Due; }

        private static readonly Dictionary<long, RegrowInfo> _regrow = new Dictionary<long, RegrowInfo>();
        /// <summary>2026-12-18 引种入史：已记过「引种」的 城市|作物（首次种下时写本纪/实录 + 全史 + 太守事迹）。</summary>
        private static readonly HashSet<string> _introduced = new HashSet<string>();
        private static readonly HashSet<Building> _allowDestroy = new HashSet<Building>();
        /// <summary>我们亲手种下的经济作物建筑（区分野生扩散进来的同种植物）。</summary>
        private static readonly HashSet<Building> _planted = new HashSet<Building>();
        private static float _nextMaintain;
        private static City _curCity;
        private static int _logs;
        private static bool _jobsDone;

        // 引种（种子贸易）：普通城每年随机 1 种；商业城全要
        private static readonly Dictionary<long, string> _wantCrop = new Dictionary<long, string>();
        /// <summary>城市适种缓存（辖区有对应野生种群/来源的作物 asset；B2 比较优势）。每年 RollSeedWants 重算。</summary>
        private static readonly Dictionary<long, HashSet<string>> _affinity = new Dictionary<long, HashSet<string>>();
        /// <summary>矿城缓存（辖区 ≥2 处矿脉 → 采矿 +1 主矿产；B2）。</summary>
        private static readonly Dictionary<long, bool> _miningAffinity = new Dictionary<long, bool>();
        private static readonly Dictionary<long, int> _wantYear = new Dictionary<long, int>();
        private static int _seedLogs;

        // 诊断
        public static int Planted, Harvests, ReplantNeeded, AutoRegrow, VanillaBushBlocked, ReplantCapped;
        /// <summary>B2 适种加成累计（收获时 +1 主产物）。</summary>
        public static int AffinityBonus;
        /// <summary>B2 矿城加成累计（采矿时 +1 主矿产）。</summary>
        public static int MiningBonus;

        public static void Reset()
        {
            _regrow.Clear();
            _allowDestroy.Clear();
            _planted.Clear();
            _nextMaintain = 0f;
            _curCity = null;
            _logs = 0;
            _jobsDone = false;
            _wantCrop.Clear();
            _wantYear.Clear();
            _affinity.Clear();
            _miningAffinity.Clear();
            _introduced.Clear();
            _seedLogs = 0;
            AffinityBonus = 0;
            MiningBonus = 0;
            Planted = Harvests = ReplantNeeded = AutoRegrow = VanillaBushBlocked = ReplantCapped = 0;
        }

        // ═══════════ 工具 ═══════════

        private static long Key(int x, int y) { return ((long)x << 32) | (uint)y; }
        private static long KeyAt(WorldTile t) { return Key(t.x, t.y); }

        private static WorldTile TileAt(int x, int y)
        {
            WorldTile[,] m = World.world != null ? World.world.tiles_map : null;
            if (m == null) return null;
            if (x < 0 || y < 0 || x >= m.GetLength(0) || y >= m.GetLength(1)) return null;
            return m[x, y];
        }

        private static Building BuildingAt(WorldTile t)
        {
            try { return (t != null && t.hasBuilding()) ? t.building : null; } catch { return null; }
        }

        private static CropDef FindCrop(string pAssetId)
        {
            if (string.IsNullOrEmpty(pAssetId)) return null;
            for (int i = 0; i < Crops.Length; i++)
                if (Crops[i].AssetId == pAssetId) return Crops[i];
            return null;
        }

        private static int Dist(WorldTile a, WorldTile b)
        {
            if (a == null || b == null) return int.MaxValue;
            int dx = a.x - b.x, dy = a.y - b.y;
            return dx * dx + dy * dy;
        }

        /// <summary>该经济田里，某作物可种的所有锚点（主格）。1×1=每格一株；3×2=按 3×2 网格铺。</summary>
        private static List<WorldTile> Anchors(FarmPlotPlanner.Plot p, CropDef c)
        {
            List<WorldTile> list = new List<WorldTile>();
            if (p == null || c == null) return list;

            if (c.FootW <= 1 && c.FootH <= 1)
            {
                for (int x = p.x0; x < p.x0 + p.w; x++)
                    for (int y = p.y0; y < p.y0 + p.h; y++)
                    {
                        WorldTile t = TileAt(x, y);
                        if (t != null) list.Add(t);
                    }
                return list;
            }

            // 3×2：主格在底行中间（x-1..x+1、y..y+1）
            for (int by = 0; by + c.FootH <= p.h; by += c.FootH)
                for (int bx = 0; bx + c.FootW <= p.w; bx += c.FootW)
                {
                    int ax = p.x0 + bx + c.FootW / 2;
                    int ay = p.y0 + by;
                    WorldTile t = TileAt(ax, ay);
                    if (t != null) list.Add(t);
                }
            return list;
        }

        /// <summary>某锚点对应的占地格（顺序：宽×高，主格在底行中间/仅自身）。</summary>
        private static void Footprint(CropDef c, WorldTile anchor, List<WorldTile> outList)
        {
            outList.Clear();
            if (c == null || anchor == null) return;
            if (c.FootW <= 1 && c.FootH <= 1) { outList.Add(anchor); return; }

            int x0 = anchor.x - c.FootW / 2;
            int y0 = anchor.y;
            for (int dx = 0; dx < c.FootW; dx++)
                for (int dy = 0; dy < c.FootH; dy++)
                {
                    WorldTile t = TileAt(x0 + dx, y0 + dy);
                    if (t != null) outList.Add(t);
                }
        }

        private static bool IsCropBuilding(Building b, CropDef c)
        {
            return b != null && b.asset != null && c != null && b.asset.id == c.AssetId;
        }

        /// <summary>该建筑是否是我们经济田上的经济作物（供 canRemoveForFarms / startDestroyBuilding / 收获 用）。</summary>
        internal static bool IsEconCropBuilding(Building b)
        {
            try
            {
                if (b == null || b.asset == null) return false;
                // 只认「我们亲手种下的」→ 自然/野生的同种植物不算（不会被当成经济作物保护/收获）
                return _planted.Contains(b);
            }
            catch { return false; }
        }

        private static bool IsPlantedCrop(Building b, CropDef c)
        {
            return b != null && c != null && _planted.Contains(b) && b.asset != null && b.asset.id == c.AssetId;
        }

        /// <summary>
        /// 读经济田状态：已种的作物（同田取数量最多的那种；空田返回 false）+ 缺株锚点（不含等待自动续种的）。
        /// </summary>
        private static bool GetPlotState(City pCity, FarmPlotPlanner.Plot p, out CropDef pCrop, List<WorldTile> pMissing)
        {
            pCrop = null;
            string bestId = null;
            int bestN = 0;

            for (int i = 0; i < Crops.Length; i++)
            {
                CropDef c = Crops[i];
                List<WorldTile> anchors = Anchors(p, c);
                int n = 0;
                for (int k = 0; k < anchors.Count; k++)
                    if (IsPlantedCrop(BuildingAt(anchors[k]), c)) n++;
                if (n > bestN) { bestN = n; bestId = c.AssetId; }
            }

            if (bestId == null) return false;
            pCrop = FindCrop(bestId);
            if (pCrop == null) return false;

            if (pMissing != null)
            {
                List<WorldTile> expected = Anchors(p, pCrop);
                for (int k = 0; k < expected.Count; k++)
                {
                    WorldTile a = expected[k];
                    if (IsPlantedCrop(BuildingAt(a), pCrop)) continue;
                    if (BuildingAt(a) != null) continue;                 // 被别的建筑占了（含野生植被）→ 跳过
                    if (_regrow.ContainsKey(KeyAt(a))) continue;         // 等自动续种
                    pMissing.Add(a);
                }
            }
            return true;
        }

        /// <summary>空经济田：某作物的「可种空锚点」（锚点空 + 占地格全空）。</summary>
        private static List<WorldTile> FreeAnchors(FarmPlotPlanner.Plot p, CropDef c)
        {
            List<WorldTile> free = new List<WorldTile>();
            List<WorldTile> all = Anchors(p, c);
            List<WorldTile> fp = new List<WorldTile>();
            for (int k = 0; k < all.Count; k++)
            {
                WorldTile a = all[k];
                if (a == null || BuildingAt(a) != null) continue;
                Footprint(c, a, fp);
                bool ok = true;
                for (int j = 0; j < fp.Count; j++)
                {
                    if (fp[j] == null || BuildingAt(fp[j]) != null) { ok = false; break; }
                }
                if (ok) free.Add(a);
            }
            return free;
        }

        // ═══════════ A1/B2：价格信号 + 适种（比较优势）═══════════

        /// <summary>该城 "适种" 作物集合：辖区（city.zones）有该作物的野生种群/自然来源 → 收成 +1 主产物（B2）。</summary>
        private static HashSet<string> AffinitySet(City pCity)
        {
            if (pCity == null) return null;
            long id = 0;
            try { id = pCity.getID(); } catch { return null; }
            if (id == 0) return null;
            HashSet<string> s;
            if (_affinity.TryGetValue(id, out s)) return s;
            s = new HashSet<string>();
            for (int i = 0; i < Crops.Length; i++)
            {
                CropDef cr = Crops[i];
                try { if (HasWildInTerritory(pCity, cr)) s.Add(cr.AssetId); } catch { }
            }
            _affinity[id] = s;
            return s;
        }

        internal static bool HasAffinity(City pCity, CropDef pCrop)
        {
            if (pCrop == null) return false;
            HashSet<string> s = AffinitySet(pCity);
            return s != null && s.Contains(pCrop.AssetId);
        }

        /// <summary>矿城：辖区（city.zones）内有 ≥2 处矿脉建筑 → 采矿 +1 主矿产（B2 矿城→金属）。</summary>
        private static bool IsMiningCity(City pCity)
        {
            if (pCity == null) return false;
            long id = 0;
            try { id = pCity.getID(); } catch { return false; }
            if (id == 0) return false;
            bool v;
            if (_miningAffinity.TryGetValue(id, out v)) return v;
            int n = 0;
            try
            {
                List<TileZone> zones = pCity.zones;
                if (zones != null)
                {
                    for (int zi = 0; zi < zones.Count && n < 2; zi++)
                    {
                        TileZone z = zones[zi];
                        if (z == null || z.tiles == null) continue;
                        WorldTile[] tiles = z.tiles;
                        for (int ti = 0; ti < tiles.Length && n < 2; ti++)
                        {
                            WorldTile t = tiles[ti];
                            if (t == null || !t.hasBuilding()) continue;
                            Building b = t.building;
                            if (b == null || b.asset == null) continue;
                            if (b.asset.id != null && b.asset.id.StartsWith("mineral_")) n++;
                        }
                    }
                }
            }
            catch { }
            v = n >= 2;
            _miningAffinity[id] = v;
            return v;
        }

        /// <summary>矿脉 asset → 主矿产 id。</summary>
        private static string MineralProduce(string pAssetId)
        {
            switch (pAssetId)
            {
                case "mineral_gems": return "gems";
                case "mineral_gold": return "gold";
                case "mineral_silver": return "silver";
                case "mineral_mythril": return "mythril";
                case "mineral_adamantine": return "adamantine";
                case "mineral_metals": return "common_metals";
                case "mineral_stone": return "stone";
                case "mineral_bones": return "bones";
            }
            return null;
        }

        /// <summary>B2 矿城加成：矿城采矿 → 城市 +1 主矿产。</summary>
        private static void TryMiningBonus(Building pBuilding)
        {
            try
            {
                if (pBuilding == null || pBuilding.asset == null) return;
                string aid = pBuilding.asset.id;
                if (string.IsNullOrEmpty(aid) || !aid.StartsWith("mineral_")) return;
                string res = MineralProduce(aid);
                if (res == null) return;
                WorldTile t = pBuilding.current_tile;
                if (t == null || t.zone == null) return;
                City city = t.zone.city;
                if (city == null) return;
                if (!IsMiningCity(city)) return;
                int added = 0;
                try { added = city.addResourcesToRandomStockpile(res, 1); } catch { added = 0; }
                if (added > 0) MiningBonus += added;
            }
            catch { }
        }

        /// <summary>
        /// A1：单株「预期收益」= Σ(产出×该城现价) + 适种加成(主产物×1) − 种子成本×现价。
        /// 现价走 EconomySystem.CurrentPrice（基准 × 库存/目标浮动）→ 种什么随行情变。
        /// </summary>
        internal static int ExpectedProfit(City pCity, CropDef pCrop)
        {
            if (pCity == null || pCrop == null) return 0;
            try
            {
                int rev = 0;
                if (pCrop.YieldIds != null && pCrop.YieldAmts != null)
                {
                    for (int i = 0; i < pCrop.YieldIds.Length && i < pCrop.YieldAmts.Length; i++)
                        rev += EconomySystem.CurrentPrice(pCity, pCrop.YieldIds[i]) * pCrop.YieldAmts[i];
                }
                if (HasAffinity(pCity, pCrop))
                    rev += EconomySystem.CurrentPrice(pCity, pCrop.ProduceId);
                int cost = EconomySystem.CurrentPrice(pCity, pCrop.ProduceId) * pCrop.Cost;
                return rev - cost;
            }
            catch { return 0; }
        }

        /// <summary>按「预期收益」降序排作物（同收益保持作物表顺序）→ A1：空田/空位按利润选种。</summary>
        private static CropDef[] OrderedCrops(City pCity)
        {
            int n = Crops.Length;
            CropDef[] arr = new CropDef[n];
            int[] prof = new int[n];
            for (int i = 0; i < n; i++)
            {
                arr[i] = Crops[i];
                prof[i] = ExpectedProfit(pCity, Crops[i]);
            }
            for (int i = 1; i < n; i++)
            {
                CropDef c = arr[i];
                int pv = prof[i];
                int j = i - 1;
                while (j >= 0 && prof[j] < pv)
                {
                    arr[j + 1] = arr[j];
                    prof[j + 1] = prof[j];
                    j--;
                }
                arr[j + 1] = c;
                prof[j + 1] = pv;
            }
            return arr;
        }

        /// <summary>按「预期收益」降序，找第一个「库存够 1 株 且 有空位」的作物（引种目标优先）。</summary>
        private static CropDef PickPlantedCrop(City pCity, FarmPlotPlanner.Plot p)
        {
            // 引种目标优先（够 1 株 & 有空位）
            CropDef want = WantCrop(pCity);
            if (want != null)
            {
                int st = 0;
                try { st = pCity.getResourcesAmount(want.ProduceId); } catch { st = 0; }
                if (st >= want.Cost && FreeAnchors(p, want).Count > 0) return want;
            }
            CropDef[] order = OrderedCrops(pCity);
            for (int i = 0; i < order.Length; i++)
            {
                CropDef c = order[i];
                int stock = 0;
                try { stock = pCity.getResourcesAmount(c.ProduceId); } catch { stock = 0; }
                if (stock < c.Cost) continue;
                if (FreeAnchors(p, c).Count <= 0) continue;
                return c;
            }
            return null;
        }

        /// <summary>该城是否有「经济田待种植」的工作（供采集岗分配兜底）。</summary>
        internal static bool HasPlantWork(City pCity)
        {
            try
            {
                if (pCity == null) return false;
                List<FarmPlotPlanner.Plot> plots = FarmPlotPlanner.GetPlotsInternal(pCity);
                for (int i = 0; i < plots.Count; i++)
                {
                    FarmPlotPlanner.Plot p = plots[i];
                    if (!p.econ) continue;

                    CropDef crop;
                    List<WorldTile> missing = new List<WorldTile>();
                    if (!GetPlotState(pCity, p, out crop, missing))
                    {
                        if (PickPlantedCrop(pCity, p) != null) return true;
                    }
                    else
                    {
                        if (crop != null && missing.Count > 0)
                        {
                            try { if (pCity.getResourcesAmount(crop.ProduceId) >= crop.Cost) return true; } catch { }
                        }
                        if (PickPlantedCrop(pCity, p) != null) return true;   // 剩余空位可补种 / 引种
                    }
                }
            }
            catch { }
            return false;
        }

        // ═══════════ 采集工：找待种田 / 种植 ═══════════

        /// <summary>
        /// 采集工找目标（BehFindFarmField prefix 调用）：
        ///   · 空经济田 → 按「产物最贵」挑作物（整块田付得起）→ 第一个锚点；
        ///   · 有作物的经济田 → 缺株锚点（1/5 重种；产物够 1 株成本）。
        /// </summary>
        internal static WorldTile FindPlantTarget(Actor pActor)
        {
            try
            {
                if (pActor == null || pActor.city == null || pActor.current_tile == null) return null;
                City city = pActor.city;
                List<FarmPlotPlanner.Plot> plots = FarmPlotPlanner.GetPlotsInternal(city);

                WorldTile best = null;
                int bestD = int.MaxValue;

                for (int i = 0; i < plots.Count; i++)
                {
                    FarmPlotPlanner.Plot p = plots[i];
                    if (!p.econ) continue;

                    CropDef crop;
                    List<WorldTile> missing = new List<WorldTile>();
                    if (!GetPlotState(city, p, out crop, missing))
                    {
                        // 空经济田：优先种产物最贵的（按 Value 降序找第一个能种 ≥1 株的作物）
                        CropDef pick = PickPlantedCrop(city, p);
                        if (pick == null) continue;
                        List<WorldTile> free = FreeAnchors(p, pick);
                        if (free.Count == 0) continue;
                        WorldTile a = null;
                        int dBest = int.MaxValue;
                        for (int k = 0; k < free.Count; k++)
                        {
                            int d0 = Dist(pActor.current_tile, free[k]);
                            if (d0 < dBest) { dBest = d0; a = free[k]; }
                        }
                        if (a != null && dBest < bestD) { bestD = dBest; best = a; }
                        continue;
                    }

                    bool found = false;
                    if (crop != null && missing.Count > 0)
                    {
                        int stock = 0;
                        try { stock = city.getResourcesAmount(crop.ProduceId); } catch { stock = 0; }
                        if (stock >= crop.Cost)
                        {
                            for (int k = 0; k < missing.Count; k++)
                            {
                                int d = Dist(pActor.current_tile, missing[k]);
                                if (d < bestD) { bestD = d; best = missing[k]; found = true; }
                            }
                        }
                    }
                    if (found) continue;

                    // 已有作物田的剩余空位：引种目标优先 → 最贵
                    CropDef pick2 = PickPlantedCrop(city, p);
                    if (pick2 == null) continue;
                    List<WorldTile> free2 = FreeAnchors(p, pick2);
                    if (free2.Count == 0) continue;
                    WorldTile a2 = null;
                    int dBest2 = int.MaxValue;
                    for (int k = 0; k < free2.Count; k++)
                    {
                        int d0 = Dist(pActor.current_tile, free2[k]);
                        if (d0 < dBest2) { dBest2 = d0; a2 = free2[k]; }
                    }
                    if (a2 != null && dBest2 < bestD) { bestD = dBest2; best = a2; }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>
        /// 采集工执行种植（BehPlantCrops prefix 调用）：
        ///   · 空经济田：按产物最贵挑作物（整块成本付得起），一次把整块铺满（每株 2 产物）；
        ///   · 有作物的经济田：补种缺株（同作物，每株 2 产物；不够则尽量补）。
        /// </summary>
        internal static bool PlantAt(City pCity, WorldTile pTile)
        {
            try
            {
                if (pCity == null || pTile == null) return false;
                FarmPlotPlanner.Plot p = FarmPlotPlanner.FindEconPlot(pCity, pTile);
                if (p == null) return false;

                CropDef crop;
                List<WorldTile> missing = new List<WorldTile>();
                bool hasCrop = GetPlotState(pCity, p, out crop, missing);

                List<WorldTile> fp = new List<WorldTile>();
                int planted = 0;

                // ① 已有作物的田：缺株 → 先按同作物补种（每株 Cost；产物不够则尽量补）
                if (hasCrop && crop != null && missing.Count > 0)
                {
                    int stock2 = 0;
                    try { stock2 = pCity.getResourcesAmount(crop.ProduceId); } catch { stock2 = 0; }
                    int can2 = stock2 / crop.Cost;
                    if (can2 > 0)
                    {
                        int n = Math.Min(missing.Count, can2);
                        for (int i = 0; i < n; i++)
                        {
                            WorldTile a = missing[i];
                            if (a == null || BuildingAt(a) != null) continue;
                            Footprint(crop, a, fp);
                            bool free = true;
                            for (int j = 0; j < fp.Count; j++)
                            {
                                if (fp[j] == null || BuildingAt(fp[j]) != null) { free = false; break; }
                            }
                            if (!free) continue;

                            try { pCity.takeResource(crop.ProduceId, crop.Cost); } catch { continue; }
                            Building b = null;
                            try { b = World.world.buildings.addBuilding(crop.AssetId, a, false, false, BuildPlacingType.New); } catch { }
                            if (b != null) { _planted.Add(b); planted++; }
                        }
                        if (planted > 0)
                        {
                            Planted += planted;
                            if (_logs < 200)
                            {
                                _logs++;
                                ExtLog.Info($"EconFarm: [{pCity.name}] 补种 {crop.AssetId} ×{planted}（{crop.ProduceId} -{planted * crop.Cost}）");
                            }
                        }
                    }
                }

                // ② 剩余空位：引种目标优先 → 再按「产物最贵」把空位填满（每株 Cost）
                int g = GreedyPlant(pCity, p, fp);
                if (g > 0) planted += g;
                return planted > 0;
            }
            catch (Exception e) { ExtLog.Debug("EconFarm.PlantAt: " + e.Message); return false; }
        }

        /// <summary>把一块田剩余空位按「引种目标优先 → 产物最贵」种满（有空位 & 库存够就种）。</summary>
        private static int GreedyPlant(City pCity, FarmPlotPlanner.Plot p, List<WorldTile> fp)
        {
            int planted = 0;
            CropDef want = WantCrop(pCity);
            if (want != null) planted += PlantCropOnPlot(pCity, p, want, fp);

            CropDef[] order = OrderedCrops(pCity);      // A1：按预期收益（价格+适种）排序
            for (int ci = 0; ci < order.Length; ci++)
            {
                CropDef c = order[ci];
                if (want != null && c.AssetId == want.AssetId) continue;
                planted += PlantCropOnPlot(pCity, p, c, fp);
            }
            return planted;
        }

        /// <summary>按库存尽可能把某作物种到某块田的空位上；返回种了几株（并记日志）。</summary>
        private static int PlantCropOnPlot(City pCity, FarmPlotPlanner.Plot p, CropDef c, List<WorldTile> fp)
        {
            List<WorldTile> free = FreeAnchors(p, c);
            if (free.Count == 0) return 0;
            int stock = 0;
            try { stock = pCity.getResourcesAmount(c.ProduceId); } catch { stock = 0; }
            int can = stock / c.Cost;
            if (can <= 0) return 0;

            int got = 0;
            for (int k = 0; k < free.Count && got < can; k++)
            {
                WorldTile a = free[k];
                if (a == null || BuildingAt(a) != null) continue;
                Footprint(c, a, fp);
                bool ok = true;
                for (int j = 0; j < fp.Count; j++)
                {
                    if (fp[j] == null || BuildingAt(fp[j]) != null) { ok = false; break; }
                }
                if (!ok) continue;

                try { pCity.takeResource(c.ProduceId, c.Cost); } catch { break; }
                Building b = null;
                try { b = World.world.buildings.addBuilding(c.AssetId, a, false, false, BuildPlacingType.New); } catch { }
                if (b != null) { _planted.Add(b); got++; }
            }
            if (got > 0)
            {
                Planted += got;
                NotifyIntroduced(pCity, c);
                if (_logs < 200)
                {
                    _logs++;
                    ExtLog.Info($"EconFarm: [{pCity.name}] 种 {c.AssetId} ×{got}（{c.ProduceId} -{got * c.Cost}）");
                }
            }
            return got;
        }

        /// <summary>引种入史（2026-12-18）：某城首次种下某经济作物 → 本纪/实录 + 全史 CropIntroduced + 太守/王 列传「事迹」。</summary>
        private static void NotifyIntroduced(City pCity, CropDef pCrop)
        {
            try
            {
                if (pCity == null || pCrop == null) return;
                long cid = 0;
                try { cid = pCity.getID(); } catch { return; }
                if (!_introduced.Add(cid + "|" + pCrop.AssetId)) return;
                try { ZongFaZhiExt.Chronicle.Ext1Chronicle.CropIntroduced(pCity.kingdom, pCity, pCrop.AssetId, CropDisplayName(pCrop.AssetId)); } catch { }
            }
            catch { }
        }

        private static string CropDisplayName(string pAsset)
        {
            switch (pAsset)
            {
                case "crystal_plant": return "宝石植株";
                case "fruit_bush": return "浆果丛";
                case "candy_plant": return "糖果植株";
                case "desert_plant": return "沙漠莓";
                case "snow_plant": return "雪瓜";
                case "corrupted_plant": return "邪甜菜";
                case "flame_flower": return "辣椒花";
                case "green_herb": return "草药";
                case "mushroom_red": return "红蘑菇";
            }
            return string.IsNullOrEmpty(pAsset) ? "新作物" : pAsset;
        }

        /// <summary>田格被铲/移除时调用：忘掉该格上的经济作物登记（之后可正常拆）。</summary>
        internal static void ForgetField(WorldTile pTile)
        {
            try
            {
                if (pTile == null || !pTile.hasBuilding()) return;
                Building b = pTile.building;
                if (b != null) _planted.Remove(b);
            }
            catch { }
        }

        // ═══════════ 引种 / 种子贸易（缺作物城采购来种）═══════════

        /// <summary>9 种经济作物产物（= 种子 / 可贸易商品；顺序按 Value 降序）。</summary>
        internal static readonly string[] SeedProduces =
        {
            "gems", "berries", "candy", "desert_berries", "snow_cucumbers",
            "evil_beets", "peppers", "herbs", "mushrooms"
        };

        /// <summary>各作物「对应野生种群/自然来源」：本城辖区（city.zones 领地格）出现任一 → 视为本地已有来源，不引种。</summary>
        private static readonly Dictionary<string, string[]> WildSources = new Dictionary<string, string[]>
        {
            { "crystal_plant",   new[] { "crystal_plant", "crystal_tree", "mineral_gems" } },
            { "fruit_bush",      new[] { "fruit_bush" } },
            { "candy_plant",     new[] { "candy_plant", "candy_tree" } },
            { "desert_plant",    new[] { "desert_plant" } },
            { "snow_plant",      new[] { "snow_plant" } },
            { "corrupted_plant", new[] { "corrupted_plant" } },
            { "flame_flower",    new[] { "flame_flower" } },
            { "green_herb",      new[] { "green_herb", "jungle_plant", "swamp_plant", "swamp_plant_big", "flower", "jungle_flower", "wasteland_flower", "birch_plant", "maple_plant", "flower_plant", "garlic_plant", "rocklands_plant", "celestial_plant", "singularity_plant", "clover_plant", "paradox_plant", "snow_plant", "savanna_plant" } },
            { "mushroom_red",    new[] { "mushroom_red", "mushroom_green", "mushroom_teal", "mushroom_white", "mushroom_yellow", "mushroom_tree" } },
        };

        internal static bool IsSeedProduce(string pProduceId)
        {
            if (string.IsNullOrEmpty(pProduceId)) return false;
            for (int i = 0; i < SeedProduces.Length; i++)
                if (SeedProduces[i] == pProduceId) return true;
            return false;
        }

        internal static CropDef CropForProduce(string pProduceId)
        {
            for (int i = 0; i < Crops.Length; i++)
                if (Crops[i].ProduceId == pProduceId) return Crops[i];
            return null;
        }

        /// <summary>起步量（默认种子目标）：1×1 作物 4（4 株），3×2 作物 2（够种 1 株 + 1 备用）。</summary>
        internal static int SeedStart(CropDef pCrop)
        {
            if (pCrop == null) return 4;
            return (pCrop.FootW <= 1 && pCrop.FootH <= 1) ? 4 : 2;
        }

        /// <summary>种子/作物产物的目标储备（所有城都留这么多当种子/口粮；买家按需采购）。</summary>
        internal static int SeedTargetFor(City pCity, string pProduceId)
        {
            CropDef c = CropForProduce(pProduceId);
            if (c == null) return 4;
            return SeedStart(c);
        }

        /// <summary>该城是否想引入这种作物产物：商业城全要；普通城只买本城当前「引种目标」那一种。</summary>
        internal static bool WantsSeed(City pCity, string pProduceId)
        {
            try
            {
                CropDef crop = CropForProduce(pProduceId);
                if (crop == null || pCity == null) return false;
                if (!HasEconPlot(pCity)) return false;
                // A1：引种采购按"回本"判定 —— 预期收益为负就不买种子
                if (ExpectedProfit(pCity, crop) < 0) return false;
                if (IsCommercialCity(pCity)) return true;
                string want;
                if (!_wantCrop.TryGetValue(pCity.getID(), out want) || want == null) return false;
                return want == crop.AssetId;
            }
            catch { return false; }
        }

        /// <summary>普通城当前引种目标作物（商业城/无目标 → null）。</summary>
        internal static CropDef WantCrop(City pCity)
        {
            try
            {
                if (pCity == null || IsCommercialCity(pCity)) return null;
                string w;
                if (!_wantCrop.TryGetValue(pCity.getID(), out w) || w == null) return null;
                return FindCrop(w);
            }
            catch { return null; }
        }

        /// <summary>该城是否有"引种目标"（用于：没市场的普通城也可派商人买种子）。</summary>
        internal static bool HasSeedWant(City pCity)
        {
            try
            {
                if (pCity == null) return false;
                if (!HasEconPlot(pCity)) return false;
                if (IsCommercialCity(pCity)) return true;
                return WantCrop(pCity) != null;
            }
            catch { return false; }
        }

        private static bool HasEconPlot(City pCity)
        {
            try
            {
                List<FarmPlotPlanner.Plot> plots = FarmPlotPlanner.GetPlotsInternal(pCity);
                if (plots == null) return false;
                for (int i = 0; i < plots.Count; i++)
                {
                    FarmPlotPlanner.Plot p = plots[i];
                    if (p != null && p.econ && p.Area > 0) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool IsCommercialCity(City pCity)
        {
            try { return StateKindSystem.GetCityKind(pCity) == StateKind.Commercial; }
            catch { return false; }
        }

        /// <summary>
        /// 每几块田取 1 块作经济田：商业城 / 据点 = 2（一半）；其余 = 4（1/4）。
        /// （用户 2026-12-17：商业城和据点解禁经济田比例，改成一半经济田）
        /// </summary>
        internal static int EconEveryFor(City pCity)
        {
            try
            {
                StateKind k = StateKindSystem.ProductionKind(pCity);
                if (k == StateKind.Commercial || k == StateKind.Stronghold) return 2;
            }
            catch { }
            return ECON_EVERY;
        }

        /// <summary>该城是否"商业城/据点"（采集工上限 = 农夫数，与农夫一样多）。</summary>
        private static bool IsHalfEconCity(City pCity)
        {
            try
            {
                StateKind k = StateKindSystem.ProductionKind(pCity);
                return k == StateKind.Commercial || k == StateKind.Stronghold;
            }
            catch { return false; }
        }

        /// <summary>该作物是否已在城里的经济田上种着（我们种的）。</summary>
        private static bool IsPlantedInCity(City pCity, CropDef pCrop)
        {
            if (pCrop == null || _planted.Count == 0) return false;
            foreach (Building b in _planted)
            {
                try
                {
                    if (b == null || b.asset == null || b.asset.id != pCrop.AssetId) continue;
                    WorldTile t = b.current_tile;
                    if (t != null && t.zone != null && ReferenceEquals(t.zone.city, pCity)) return true;
                }
                catch { }
            }
            return false;
        }

        /// <summary>本城辖区（city.zones 领地格）内是否有该作物的野生种群/自然来源。</summary>
        private static bool HasWildInTerritory(City pCity, CropDef pCrop)
        {
            if (pCrop == null) return false;
            string[] wild;
            if (!WildSources.TryGetValue(pCrop.AssetId, out wild)) wild = new[] { pCrop.AssetId };
            try
            {
                List<TileZone> zones = pCity.zones;
                if (zones == null) return false;
                for (int zi = 0; zi < zones.Count; zi++)
                {
                    TileZone z = zones[zi];
                    if (z == null || z.tiles == null) continue;
                    WorldTile[] tiles = z.tiles;
                    for (int ti = 0; ti < tiles.Length; ti++)
                    {
                        WorldTile t = tiles[ti];
                        if (t == null || !t.hasBuilding()) continue;
                        Building b = t.building;
                        if (b == null || b.asset == null) continue;
                        if (_planted.Contains(b)) continue;          // 我们种的算"在种植"，不算野生
                        string aid = b.asset.id;
                        for (int wi = 0; wi < wild.Length; wi++)
                            if (wild[wi] == aid) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 每年一次（Economy 年度结算前）：
        ///   · 普通城：随机挑 1 种「当前没在种植 且 辖区无对应野生种群」的作物作为引种目标；
        ///     种上 / 出现野生种群 / 卡 3 年 → 换下一种（逐年滚动，慢慢把各种作物都试过来）。
        ///   · 商业城：不设单一目标 —— WantsSeed 放行全部作物（"尝试种所有类型"）。
        /// </summary>
        internal static void RollSeedWants(List<City> pCities)
        {
            if (!Enabled || pCities == null) return;
            int year = 0;
            try { year = Date.getCurrentYear(); } catch { }
            _affinity.Clear();      // B2：适种每年重算（地形/野生种群变化）

            if (_wantCrop.Count > 0)
            {
                HashSet<long> alive = new HashSet<long>();
                for (int i = 0; i < pCities.Count; i++)
                {
                    City c0 = pCities[i];
                    if (c0 == null) continue;
                    try { alive.Add(c0.getID()); } catch { }
                }
                List<long> dead = null;
                foreach (long id0 in _wantCrop.Keys)
                    if (!alive.Contains(id0)) { if (dead == null) dead = new List<long>(); dead.Add(id0); }
                if (dead != null)
                    for (int i = 0; i < dead.Count; i++) { _wantCrop.Remove(dead[i]); _wantYear.Remove(dead[i]); }
            }

            for (int ci = 0; ci < pCities.Count; ci++)
            {
                City c = pCities[ci];
                if (c == null) continue;
                try { if (c.isRekt()) continue; } catch { continue; }

                long id = 0;
                try { id = c.getID(); } catch { }
                if (id == 0) continue;

                if (!HasEconPlot(c) || IsCommercialCity(c))
                {
                    _wantCrop.Remove(id);
                    _wantYear.Remove(id);
                    continue;
                }

                string cur;
                bool has = _wantCrop.TryGetValue(id, out cur) && cur != null;
                CropDef curCrop = has ? FindCrop(cur) : null;
                if (has && curCrop != null)
                {
                    bool planted = IsPlantedInCity(c, curCrop);
                    bool wild = HasWildInTerritory(c, curCrop);
                    if (!planted && !wild)
                    {
                        int since = year;
                        _wantYear.TryGetValue(id, out since);
                        if (year - since < 3) continue;      // 还在等采购 / 同国调拨
                    }
                    // 已种上 / 出现野生种群 / 卡 3 年 → 换下一种
                }

                List<CropDef> cand = new List<CropDef>();
                for (int i = 0; i < Crops.Length; i++)
                {
                    CropDef cr = Crops[i];
                    if (IsPlantedInCity(c, cr)) continue;
                    if (HasWildInTerritory(c, cr)) continue;
                    if (ExpectedProfit(c, cr) < 0) continue;      // A1：不引入预期亏本的作物
                    cand.Add(cr);
                }
                if (cand.Count == 0)
                {
                    _wantCrop.Remove(id);
                    _wantYear.Remove(id);
                    continue;
                }

                int idx = (int)(Randy.random() * cand.Count);
                if (idx < 0) idx = 0;
                if (idx >= cand.Count) idx = cand.Count - 1;
                CropDef pick = cand[idx];
                _wantCrop[id] = pick.AssetId;
                _wantYear[id] = year;

                if (_seedLogs < 200)
                {
                    _seedLogs++;
                    ExtLog.Info($"EconFarm: [{c.name}] 引种目标 → {pick.AssetId}（本地无野生种群且未种；拟采购 {pick.ProduceId} 起步 {SeedStart(pick)}；预期收益 {ExpectedProfit(c, pick):+0}）");
                }
            }
        }

        // ═══════════ 采集工任务表（幂等）═══════════

        private static void EnsureJobs()
        {
            if (_jobsDone) return;
            try
            {
                ActorJobLibrary lib = AssetManager.job_actor;
                if (lib == null) return;
                ApplyJobs(lib);
                _jobsDone = true;
            }
            catch { }
        }

        private static void ApplyJobs(ActorJobLibrary pLib)
        {
            if (pLib == null) return;
            string[] ids = { "gatherer_bushes", "gatherer_herbs", "gatherer_honey" };
            int n = 0;
            for (int i = 0; i < ids.Length; i++)
            {
                ActorJob job = null;
                try { job = pLib.get(ids[i]); } catch { }
                if (job == null || job.tasks == null) continue;
                bool has = false;
                for (int k = 0; k < job.tasks.Count; k++)
                {
                    if (job.tasks[k] != null && job.tasks[k].id == TaskPlant) { has = true; break; }
                }
                if (has) continue;
                TaskContainer<BehaviourActorCondition, Actor> tc = new TaskContainer<BehaviourActorCondition, Actor>();
                tc.id = TaskPlant;
                job.tasks.Insert(0, tc);   // 采集工先看有没有经济田要种，再采集
                n++;
            }
            if (n > 0) ExtLog.Info($"EconFarm: 采集工任务表已插入 {TaskPlant}（{n} 个采集岗）");
        }

        /// <summary>清掉 _planted 里已不在田里的（被拆/被砍/被采）。</summary>
        private static void PrunePlanted()
        {
            if (_planted.Count == 0) return;
            List<Building> dead = null;
            foreach (Building b in _planted)
            {
                bool ok = false;
                try
                {
                    if (b != null && b.asset != null)
                    {
                        WorldTile t = b.current_tile;
                        if (t != null && t.hasBuilding() && t.building == b) ok = true;
                    }
                }
                catch { }
                if (!ok) { if (dead == null) dead = new List<Building>(); dead.Add(b); }
            }
            if (dead != null)
                for (int i = 0; i < dead.Count; i++) _planted.Remove(dead[i]);
        }

        private static string Detail(Dictionary<string, int> pMap)
        {
            if (pMap == null || pMap.Count == 0) return "";
            List<KeyValuePair<string, int>> arr = new List<KeyValuePair<string, int>>(pMap);
            arr.Sort((a, b) => b.Value.CompareTo(a.Value));
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < arr.Count && i < 5; i++)
            {
                if (i > 0) sb.Append("、");
                sb.Append(arr[i].Key).Append("×").Append(arr[i].Value);
            }
            return sb.ToString();
        }

        /// <summary>
        /// 清掉「我们自己田格上」的野生植被：
        ///   · 自然群落 / 我们自己作物扩散落到田里的（不在 _planted 里的 flora 建筑）→ 拆掉；
        ///   · 经济田上的麦子（旧档）由 ConvertWheatOnEcon 处理；
        ///   · 麦与我们的经济作物保留。
        /// </summary>
        private static void CleanWildOnFields()
        {
            List<City> list = World.world.cities.list;
            if (list == null) return;
            int n = 0;
            Dictionary<string, int> byCity = new Dictionary<string, int>();
            Dictionary<string, int> byAsset = new Dictionary<string, int>();
            List<string> samples = new List<string>();
            for (int ci = 0; ci < list.Count; ci++)
            {
                City c = list[ci];
                if (c == null || c.data == null) continue;
                try { if (c.isRekt()) continue; } catch { continue; }

                HashSet<WorldTile> own = FarmPlotPlanner.GetOwnInternal(c);
                if (own == null || own.Count == 0) continue;
                foreach (WorldTile t in own)
                {
                    if (t == null || !t.hasBuilding()) continue;
                    Building b = t.building;
                    if (b == null || b.asset == null) continue;
                    if (b.asset.wheat) continue;
                    if (_planted.Contains(b)) continue;
                    if (!b.asset.flora) continue;
                    string aid = b.asset.id;
                    // 2026-12-18：poop（动物粪便）也是 flora 建筑 → 不能当"野生植被"拆（它是肥料，manure_cleaner 会收）
                    if (aid == "poop") continue;
                    if (samples.Count < 8) samples.Add($"{c.name}({t.x},{t.y}){aid}");
                    try { b.startDestroyBuilding(); n++; } catch { continue; }
                    if (byCity.ContainsKey(c.name)) byCity[c.name]++; else byCity[c.name] = 1;
                    if (byAsset.ContainsKey(aid)) byAsset[aid]++; else byAsset[aid] = 1;
                }
            }
            if (n > 0)
            {
                ExtLog.Info($"EconFarm: 清理农田上的野生植被 {n} 株（田格上非我们种的 flora；{Detail(byCity)}；{Detail(byAsset)}；例：{string.Join("、", samples)}）");
            }
        }

        /// <summary>旧存档兼容：经济田上若还种着麦子 → 清掉，等采集工种经济作物。</summary>
        /// <summary>2026-12-19：清掉长在道路（Type.road）上的植被（树/草/花；flora 建筑）。每秒一次，直到干净。</summary>
        private static void CleanRoadVegetation()
        {
            try
            {
                if (World.world == null || World.world.buildings == null) return;
                int n = 0;
                Dictionary<string, int> byAsset = new Dictionary<string, int>();
                List<string> samples = new List<string>();
                foreach (Building b in World.world.buildings)
                {
                    if (b == null || b.asset == null || b.data == null) continue;
                    if (!b.asset.flora) continue;
                    WorldTile t = null;
                    try { t = b.current_tile; } catch { }
                    if (t == null || t.Type == null || !t.Type.road) continue;
                    string aid = b.asset.id ?? "";
                    if (samples.Count < 8) samples.Add("(" + t.x + "," + t.y + ")" + aid);
                    // 2026-12-19：若这是我们在经济田种下的作物（_planted，如 fruit_bush）—— StartDestroyPrefix 会拦，
                    //   之前会每秒重复「清理」同一株、永远清不掉 → 这里先放行（_allowDestroy）并从 _planted 摘掉。
                    if (_planted.Contains(b))
                    {
                        try { _allowDestroy.Add(b); _planted.Remove(b); } catch { }
                    }
                    try { b.startDestroyBuilding(); n++; } catch { continue; }
                    if (byAsset.ContainsKey(aid)) byAsset[aid]++; else byAsset[aid] = 1;
                }
                if (n > 0)
                    ExtLog.Info($"EconFarm: 清理道路上的植被 {n} 株（树/草/花落在道路上 → 拆；{Detail(byAsset)}；例：{string.Join("、", samples)}）");
            }
            catch (Exception e) { ExtLog.Debug("EconFarm.CleanRoadVegetation: " + e.Message); }
        }

        private static void ConvertWheatOnEcon()
        {
            List<City> list = World.world.cities.list;
            if (list == null) return;
            int n = 0, nonOwn = 0;
            Dictionary<string, int> byCity = new Dictionary<string, int>();
            List<string> samples = new List<string>();
            for (int ci = 0; ci < list.Count; ci++)
            {
                City c = list[ci];
                if (c == null || c.data == null) continue;
                try { if (c.isRekt()) continue; } catch { continue; }

                HashSet<WorldTile> own = FarmPlotPlanner.GetOwnInternal(c);
                List<FarmPlotPlanner.Plot> plots = FarmPlotPlanner.GetPlotsInternal(c);
                for (int pi = 0; pi < plots.Count; pi++)
                {
                    FarmPlotPlanner.Plot p = plots[pi];
                    if (!p.econ) continue;
                    for (int x = p.x0; x < p.x0 + p.w; x++)
                        for (int y = p.y0; y < p.y0 + p.h; y++)
                        {
                            WorldTile t = TileAt(x, y);
                            if (t == null) continue;
                            Building b = BuildingAt(t);
                            if (b == null || b.asset == null || !b.asset.wheat) continue;
                            bool mine = own != null && own.Contains(t);
                            if (!mine) { nonOwn++; if (samples.Count < 6) samples.Add($"{c.name}({x},{y})非own"); continue; }
                            if (samples.Count < 8) samples.Add($"{c.name}({x},{y})plot{pi}");
                            try { b.startDestroyBuilding(); n++; } catch { continue; }
                            if (byCity.ContainsKey(c.name)) byCity[c.name]++; else byCity[c.name] = 1;
                        }
                }
            }
            if (n > 0 || nonOwn > 0)
            {
                string extra = nonOwn > 0 ? $"；非我方田格 {nonOwn} 株(未拆)" : "";
                ExtLog.Info($"EconFarm: 清理经济田上的麦子 {n} 株（待采集工改种经济作物{extra}；{Detail(byCity)}；例：{string.Join("、", samples)}）");
            }
        }

        // ═══════════ 自动续种（4/5）═══════════

        public static void Tick()
        {
            if (!Enabled) return;
            try
            {
                if (World.world == null || World.world.cities == null) return;

                EnsureJobs();

                float now = Time.realtimeSinceStartup;
                if (now >= _nextMaintain)
                {
                    _nextMaintain = now + 1f;
                    try { PrunePlanted(); } catch { }
                    try { CleanWildOnFields(); } catch { }
                    // 2026-12-19：道路上的植被（树/草/花）清掉 —— 新长的已被 GrowOnTilePrefix/GrowRandomPrefix 拦；
                    //   这里清旧档存量（21:46 档路面上 79 棵树）。
                    try { CleanRoadVegetation(); } catch { }
                    // 兼容旧存档：经济田上原有的麦子清掉（改由采集工种经济作物）
                    try { ConvertWheatOnEcon(); } catch { }
                }

                if (_regrow.Count == 0) return;
                List<long> done = null;

                foreach (KeyValuePair<long, RegrowInfo> kv in _regrow)
                {
                    if (now < kv.Value.Due) continue;
                    long k = kv.Key;
                    int x = (int)(k >> 32);
                    int y = (int)(k & 0xffffffff);
                    WorldTile t = TileAt(x, y);
                    if (t == null) { if (done == null) done = new List<long>(); done.Add(k); continue; }
                    City c = t.zone != null ? t.zone.city : null;
                    if (c == null || !FarmPlotPlanner.IsEconTile(c, t)) { if (done == null) done = new List<long>(); done.Add(k); continue; }
                    if (BuildingAt(t) != null) { if (done == null) done = new List<long>(); done.Add(k); continue; }

                    if (TryAddCrop(kv.Value.CropId, t))
                    {
                        AutoRegrow++;
                        if (_logs < 200)
                        {
                            _logs++;
                            ExtLog.Info($"EconFarm: [{c.name}] 自动续种 {kv.Value.CropId}（{x},{y}）");
                        }
                    }
                    if (done == null) done = new List<long>();
                    done.Add(k);
                }

                if (done != null)
                    for (int i = 0; i < done.Count; i++) _regrow.Remove(done[i]);
            }
            catch (Exception e) { ExtLog.Debug("EconFarm.Tick: " + e.Message); }
        }

        private static bool TryAddCrop(string pCropId, WorldTile pAnchor)
        {
            try
            {
                CropDef c = FindCrop(pCropId);
                if (c == null || pAnchor == null || BuildingAt(pAnchor) != null) return false;

                List<WorldTile> fp = new List<WorldTile>();
                Footprint(c, pAnchor, fp);
                for (int j = 0; j < fp.Count; j++)
                    if (fp[j] == null || BuildingAt(fp[j]) != null) return false;

                Building b = World.world.buildings.addBuilding(c.AssetId, pAnchor, false, false, BuildPlacingType.New);
                if (b != null) _planted.Add(b);
                return b != null;
            }
            catch { return false; }
        }

        // ═══════════ 收获（每株每次 1/5 需重种）═══════════

        /// <summary>BehExtractResourcesFromBuilding → Building.extractResources 之后：掷 1/5。</summary>
        private static void ExtractPostfix(Building __instance, Actor __0)
        {
            if (!Enabled) return;
            try
            {
                if (!IsEconCropBuilding(__instance))
                {
                    try { TryMiningBonus(__instance); } catch { }     // B2：矿城采矿 +1 主矿产
                    return;
                }
                CropDef crop = FindCrop(__instance.asset.id);
                if (crop == null) return;

                WorldTile tile = __instance.current_tile;
                if (tile == null) return;
                City city = tile.zone != null ? tile.zone.city : null;
                if (city == null) return;

                Harvests++;

                // B2：比较优势 —— 辖区有对应野生种群/来源 → 每株收获 +1 主产物（适种加成）
                try
                {
                    if (HasAffinity(city, crop))
                    {
                        int added = 0;
                        try { added = city.addResourcesToRandomStockpile(crop.ProduceId, 1); } catch { added = 0; }
                        if (added > 0) AffinityBonus += added;
                    }
                }
                catch { }

                bool hit = false;
                try { hit = Randy.randomChance(REPLANT_CHANCE); } catch { }

                if (hit)
                {
                    ReplantNeeded++;
                    if (crop.AssetId == "fruit_bush")
                    {
                        // 农田果丛：默认不毁（prefix 拦下）；命中 1/5 时放行销毁 → 田空出待补种
                        try { _allowDestroy.Add(__instance); __instance.startDestroyBuilding(); } catch { }
                    }
                    // 其它（bt=6 植被/宝石植株）：原版 extractResources 已 startDestroyBuilding → 该格空出 → 采集工补种
                    if (_logs < 200)
                    {
                        _logs++;
                        ExtLog.Info($"EconFarm: [{city.name}] 收获 {crop.AssetId}（{tile.x},{tile.y}）→ 1/5 需重新种植");
                    }
                }
                else
                {
                    if (crop.AssetId != "fruit_bush")
                    {
                        // 4/5 自动续种：排进待补队列，到期自动补回（不扣产物）
                        _regrow[KeyAt(tile)] = new RegrowInfo { CropId = crop.AssetId, Due = Time.realtimeSinceStartup + REGROW_DELAY };
                    }
                    // 果丛：原版 90s 自愈（不毁丛）
                }
            }
            catch (Exception e) { ExtLog.Debug("EconFarm.ExtractPostfix: " + e.Message); }
        }

        // ═══════════ 补丁 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (!Enabled || pHarmony == null) return;

            // ① 农田上的经济作物：原版农夫别当"可清作物"
            TryPatch(pHarmony, "Building", "canRemoveForFarms", Type.EmptyTypes,
                prefix: nameof(CanRemoveForFarmsPrefix), label: "Building.canRemoveForFarms");

            // ② 农田浆果丛不毁丛
            TryPatch(pHarmony, "Building", "startDestroyBuilding", Type.EmptyTypes,
                prefix: nameof(StartDestroyPrefix), label: "Building.startDestroyBuilding");

            // ②b 兜底：农夫造田时若目标格上有植被（野草/野果）→ 不造（原版 BehMakeFarm 会直接铺在植被上）
            TryPatch(pHarmony, "BehMakeFarm", "execute", new[] { typeof(Actor) },
                prefix: nameof(MakeFarmBlockPrefix), label: "BehMakeFarm.execute");

            // ③ 收获钩子：每株每次 1/5 重种 / 4/5 自动续种
            TryPatch(pHarmony, "Building", "extractResources", new[] { typeof(Actor) },
                postfix: nameof(ExtractPostfix), label: "Building.extractResources");

            // ④ BehPlantCrops：经济田 → 采集工种植（扣产物）
            TryPatch(pHarmony, "BehPlantCrops", "execute", new[] { typeof(Actor) },
                prefix: nameof(PlantCropsPrefix), label: "BehPlantCrops.execute");

            // ⑤ BehFindFarmField：采集工找经济田；农夫跳过经济田
            TryPatch(pHarmony, "BehFindFarmField", "execute", new[] { typeof(Actor) },
                prefix: nameof(FindFarmFieldPrefix), label: "BehFindFarmField.execute");

            // ⑥ 采集工任务表：插入原版 farmer_plant_crops（放最前）
            TryPatch(pHarmony, "ActorJobLibrary", "initJobsCivs", Type.EmptyTypes,
                postfix: nameof(InitJobsPostfix), label: "ActorJobLibrary.initJobsCivs");

            // ⑦ 植被扩散拦截：① 任何植被不得扩散到农田格（田格 = farm_field）；
            //    ② 我们种的经济作物自身不扩散（避免自繁挤田/长成野群落）
            TryPatch(pHarmony, "Building", "tryToGrowOnTile",
                new[] { typeof(WorldTile), typeof(BuildingAsset), typeof(bool) },
                prefix: nameof(GrowOnTilePrefix), label: "Building.tryToGrowOnTile");
            TryPatch(pHarmony, "Building", "checkVegetationSpread", new[] { typeof(float) },
                prefix: nameof(VegetationSpreadPrefix), label: "Building.checkVegetationSpread");
            //    ③ 随机植被生长/花/肥料/poop 也走 BuildingActions.tryGrowVegetationRandom（绕过 tryToGrowOnTile）
            TryPatch(pHarmony, "BuildingActions", "tryGrowVegetationRandom",
                new[] { typeof(WorldTile), typeof(VegetationType), typeof(bool), typeof(bool), typeof(bool) },
                prefix: nameof(GrowRandomPrefix), label: "BuildingActions.tryGrowVegetationRandom");

            // ⑧ 采集工上限：合计 = 田数/4（至少 2）
            TryPatch(pHarmony, "CityBehCheckCitizenTasks", "execute", new[] { typeof(City) },
                prefix: nameof(ExecutePrefix), label: "CityBehCheckCitizenTasks.execute");
            TryPatch(pHarmony, "CityBehCheckCitizenTasks", "addToJob",
                new[] { typeof(CitizenJobAsset), typeof(CitizenJobs), typeof(int), typeof(int), typeof(int) },
                prefix: nameof(AddToJobPrefix), label: "CityBehCheckCitizenTasks.addToJob");

            // 若资产库早已初始化（补丁挂晚了）→ 立即插一次采集工任务
            EnsureJobs();
        }

        private static void TryPatch(Harmony pHarmony, string pType, string pMethod, Type[] pArgs,
            string prefix = null, string postfix = null, string label = null)
        {
            try
            {
                Type t = FarmSystem.FindGameType(pType);
                if (t == null) { ExtLog.Warn("EconFarm: 未找到 " + pType); return; }
                MethodInfo m = pArgs.Length == 0 ? t.GetMethod(pMethod, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                                                 : t.GetMethod(pMethod, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static, null, pArgs, null);
                if (m == null) { ExtLog.Warn("EconFarm: 未找到 " + pType + "." + pMethod); return; }

                HarmonyMethod pre = prefix != null ? new HarmonyMethod(typeof(EconFarmSystem), prefix) : null;
                HarmonyMethod post = postfix != null ? new HarmonyMethod(typeof(EconFarmSystem), postfix) : null;
                pHarmony.Patch(m, prefix: pre, postfix: post);
                ExtLog.Info("EconFarm: 已挂 " + (label ?? (pType + "." + pMethod)));
            }
            catch (Exception e) { ExtLog.Warn("EconFarm: 挂载失败 " + (label ?? pType) + "：" + e.Message); }
        }

        // ── 补丁实现 ──

        private static bool CanRemoveForFarmsPrefix(Building __instance, ref bool __result)
        {
            if (!Enabled || __instance == null) return true;
            if (IsEconCropBuilding(__instance)) { __result = false; return false; }
            return true;
        }

        private static bool StartDestroyPrefix(Building __instance)
        {
            if (!Enabled || __instance == null) return true;
            try
            {
                if (__instance.asset == null || __instance.asset.id != "fruit_bush") return true;
                if (!IsEconCropBuilding(__instance)) return true;
                if (_allowDestroy.Remove(__instance)) return true;   // 我们的 1/5 命中放行
                VanillaBushBlocked++;
                return false;   // 农田果丛不毁丛（拦原版 20% 毁丛等）
            }
            catch { }
            return true;
        }

        /// <summary>兜底：农夫造田的目标格上若有植被（野草/野果）→ 不造田（避免「田+野植被」）。</summary>
        private static bool MakeFarmBlockPrefix(Actor __0)
        {
            if (!Enabled || __0 == null) return true;
            try
            {
                WorldTile t = __0.beh_tile_target;
                if (t != null && t.hasBuilding() && t.building != null && t.building.asset != null && t.building.asset.flora)
                    return false;
            }
            catch { }
            return true;
        }

        /// <summary>
        /// 植被（自然/我们）不能扩散落到农田格上（farm_field）或道路上（road）→ 防止自然群落挤占经济田/麦田、
        /// 防止树长在路上。2026-12-19：加 road；另加 FarmPlotPlanner.IsOwnTile（our 田集合，顶格暂非 farm_field 也拦）。
        /// </summary>
        private static bool GrowOnTilePrefix(WorldTile __0)
        {
            if (!Enabled || __0 == null) return true;
            try
            {
                if (__0.Type != null && (__0.Type.farm_field || __0.Type.road)) return false;
                if (FarmPlotPlanner.IsOwnTile(__0)) return false;
            }
            catch { }
            return true;
        }

        /// <summary>随机植被生长（自然群落/花/肥料/poop/世界行为）不得落在农田格或道路上。</summary>
        private static bool GrowRandomPrefix(WorldTile __0)
        {
            if (!Enabled || __0 == null) return true;
            try
            {
                if (__0.Type != null && (__0.Type.farm_field || __0.Type.road)) return false;
                if (FarmPlotPlanner.IsOwnTile(__0)) return false;
            }
            catch { }
            return true;
        }

        /// <summary>我们亲手种的经济作物不自身扩散（否则会挤到别的田/长成野群落）。</summary>
        private static bool VegetationSpreadPrefix(Building __instance, float __0)
        {
            if (!Enabled || __instance == null) return true;
            try
            {
                if (_planted.Contains(__instance)) return false;
            }
            catch { }
            return true;
        }

        private static bool PlantCropsPrefix(Actor __0, ref BehResult __result)
        {
            if (!Enabled || __0 == null) return true;
            try
            {
                WorldTile tile = __0.beh_tile_target;
                City city = __0.city;
                if (tile == null || city == null) return true;
                if (!FarmPlotPlanner.IsEconTile(city, tile)) return true;   // 非经济田 → 原版种麦

                bool ok = PlantAt(city, tile);
                __result = ok ? BehResult.Continue : BehResult.Stop;
                return false;
            }
            catch { }
            return true;
        }

        private static bool FindFarmFieldPrefix(Actor __0, ref BehResult __result)
        {
            if (!Enabled || __0 == null) return true;
            try
            {
                City city = __0.city;
                if (city == null) return true;

                string jobId = null;
                try { jobId = __0.citizen_job != null ? __0.citizen_job.id : null; } catch { }
                bool gatherer = jobId == "gatherer_bushes" || jobId == "gatherer_herbs" || jobId == "gatherer_honey";

                if (gatherer)
                {
                    WorldTile econTarget = FindPlantTarget(__0);
                    if (econTarget != null)
                    {
                        __0.beh_tile_target = econTarget;
                        __result = BehResult.Continue;
                        return false;
                    }
                    __result = BehResult.Stop;
                    return false;
                }

                // 农夫：原版选最近空田/可清田，但跳过经济田 + 成熟麦优先收（原版行为）
                if (city.calculated_grown_wheat != null && city.calculated_grown_wheat.Count > 0)
                {
                    __result = BehResult.Stop;
                    return false;
                }

                WorldTileContainer box = city.calculated_farm_fields;
                if (box == null) { __result = BehResult.Stop; return false; }
                try { box.checkAddRemove(); } catch { }

                WorldTile actorTile = __0.current_tile;
                if (actorTile == null) { __result = BehResult.Stop; return false; }

                int bestD = int.MaxValue;
                WorldTile best = null;
                try
                {
                    foreach (WorldTile t in box)
                    {
                        if (t == null) continue;
                        if (t.Type == null || !t.Type.farm_field) continue;
                        if (FarmPlotPlanner.IsEconTile(city, t)) continue;   // 经济田不种麦
                        if (t.isTargeted()) continue;
                        if (!t.isSameIsland(actorTile)) continue;

                        int d = Dist(actorTile, t);
                        if (d >= bestD) continue;

                        if (t.hasBuilding())
                        {
                            Building b = t.building;
                            if (b == null || b.asset == null) continue;
                            if (b.asset.wheat) continue;
                            if (!b.canRemoveForFarms()) continue;
                        }
                        bestD = d;
                        best = t;
                    }
                }
                catch { }

                if (best != null)
                {
                    __0.beh_tile_target = best;
                    __result = BehResult.Continue;
                    return false;
                }
                __result = BehResult.Stop;
                return false;
            }
            catch { }
            return true;
        }

        private static void InitJobsPostfix(ActorJobLibrary __instance)
        {
            if (!Enabled || __instance == null) return;
            try
            {
                ApplyJobs(__instance);
                _jobsDone = true;
            }
            catch (Exception e) { ExtLog.Warn("EconFarm.InitJobsPostfix: " + e.Message); }
        }

        private static void ExecutePrefix(City __0)
        {
            _curCity = __0;
        }

        /// <summary>
        /// 采集岗上限：合计（采果+采药+采蜜）= 农夫/4，至少 2；农夫数按田数 farms_total 计。
        /// 也兜底：没有自然植被/果丛但经济田要种时，至少给 1 个采集岗名额。
        /// </summary>
        private static bool AddToJobPrefix(CitizenJobAsset __0, CitizenJobs __1, ref int __2, ref int __3, ref int __4)
        {
            if (!Enabled || __0 == null || __1 == null) return true;
            try
            {
                string id = __0.id;
                bool gatherer = id == "gatherer_bushes" || id == "gatherer_herbs" || id == "gatherer_honey";
                if (!gatherer) return true;

                City city = _curCity;
                if (city == null) return true;

                int farms = 0;
                try { if (city.tasks != null) farms = city.tasks.farms_total; } catch { }
                // 采集工合计上限：默认 = 农夫/4（至少 2）；商业城/据点 = 与农夫一样多（= 田数 farms_total，至少 2）
                int cap = IsHalfEconCity(city) ? Math.Max(2, farms) : Math.Max(2, farms / 4);

                int used = 0;
                try
                {
                    if (CitizenJobLibrary.gatherer_bushes != null) used += __1.countCurrentJobs(CitizenJobLibrary.gatherer_bushes);
                    if (CitizenJobLibrary.gatherer_herbs != null) used += __1.countCurrentJobs(CitizenJobLibrary.gatherer_herbs);
                    if (CitizenJobLibrary.gatherer_honey != null) used += __1.countCurrentJobs(CitizenJobLibrary.gatherer_honey);
                }
                catch { }

                // 原来没有该岗任务（无自然果丛/植被/蜂巢）但经济田要种 → 兜底给 1 个名额
                if (__3 <= 0)
                {
                    if (!HasPlantWork(city)) return true;
                    __3 = 1;
                }

                __4 = 0;   // 取消原版单岗上限（V_8），改由“合计上限”管
                if (used >= cap)
                {
                    __2 = 0;   // pAdd=0 → 原版 addToJob 直接 return
                    ReplantCapped++;
                    return true;
                }
                if (__2 > cap - used) __2 = cap - used;
            }
            catch { }
            return true;
        }

        public static string Stat()
        {
            return $"经济田：种植 {Planted}、收获 {Harvests}、需重种 {ReplantNeeded}、自动续种 {AutoRegrow}、拦毁丛 {VanillaBushBlocked}、适种加成 {AffinityBonus}、矿城加成 {MiningBonus}";
        }
    }
}
