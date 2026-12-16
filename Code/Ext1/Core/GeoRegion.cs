using System;
using System.Collections.Generic;
using UnityEngine;

namespace ZongFaZhiExt.Core
{
    /// <summary>
    /// 地理大区划分 v2 —— 参照现实地理（亚洲/欧洲式划界）。
    ///
    /// ═══════════ 设计思路 ═══════════
    ///
    /// v1 只把「水域」和「任意高度差」当边界，导致：
    ///   · 丘陵也被当墙，一块大陆被切得零碎
    ///   · 沙漠完全无视，撒哈拉和草原算同一区
    ///   · 没有方向感，无法命名
    ///
    /// v2 引入「屏障分级」：
    ///
    ///   硬屏障（必须切断，对应现实中的海洋与高山）
    ///     · 海洋 / 内海 / 湖泊  → type.liquid
    ///     · 高山                → rank_type == High
    ///
    ///   软屏障（不直接切断，但降低连通权重，对应沙漠戈壁与丘陵）
    ///     · 丘陵 / 低山         → rank_type == Low
    ///     · 沙漠 / 荒原         → biome_tags 含 Desert / Wasteland / Sand / Rocklands
    ///
    /// 划分流程：
    ///   1. 按硬屏障做连通块分割（得到「岛级」块）
    ///   2. 对每块统计软屏障密度
    ///   3. 块内若存在高密度软屏障带，用「软屏障加权 BFS」再切分
    ///   4. 按方位 + 地形自动命名
    ///   5. 面积 ≥ 全图 1/15 才算合格大区
    /// </summary>
    public static class GeoRegion
    {
        /// <summary>大区最小面积占全图陆地的比例（1/15，用户选定）。</summary>
        public const float MIN_AREA_RATIO = 1f / 15f;

        /// <summary>
        /// 称帝资格的「绝对面积门槛」。
        ///
        /// ═══ 双门槛规则（用户指定）═══
        ///
        ///   大区面积 ≥ 20000 格          OR
        ///   大区面积 ≥ 全图陆地 × 1/15
        ///
        /// 满足**任意一项**即算合格，可参与称帝。
        ///
        /// 为什么需要两项：
        ///   · 小地图：1/15 太小，几乎每块都合格 → 用绝对 20000 兜底质量
        ///   · 大地图：1/15 太大（288万 → 19万），几乎没块合格 → 用比例兜底
        /// ═══
        /// </summary>
        public const int MIN_AREA_ABS = 20000;

        /// <summary>
        /// 单个大区的目标面积（用户指定：全图陆地 ÷ 50000 = 目标块数，
        /// 也就是每块约 50000 格）。
        /// </summary>
        public const float TARGET_PIECE_LAND = 50000f;

        /// <summary>
        /// 单次切分允许的最大块面积。
        /// 超过此面积不做二次切分，避免超长 Dijkstra 导致卡死。
        /// </summary>
        public const int MAX_SPLITTABLE_LAND = 400000;

        /// <summary>
        /// 大区面积下限（用户指定）：
        ///   max(全图陆地 / 50, 20000 格)
        ///
        /// 作用：
        ///   · 切分时，小于此面积的子块不会再被拆
        ///   · 切完后，小于此面积的块并入相邻最大块
        ///
        /// 注意：这是「大区面积下限」，与 MIN_AREA_RATIO（称帝门槛 1/15）是两回事。
        /// </summary>
        public const int MIN_REGION_ABS = 20000;
        public const float MIN_REGION_RATIO = 1f / 50f;

        /// <summary>
        /// 大区称帝门槛：本国在大区内的陆地 ≥ 40%（与本体 IMPERIAL_LAND_RATIO 一致）。
        /// </summary>
        public const float IMPERIAL_LAND_RATIO = 0.40f;

        /// <summary>
        /// 大区称帝门槛：本国在大区内的人口 ≥ 50%（与本体 IMPERIAL_POP_RATIO 一致）。
        /// </summary>
        public const float IMPERIAL_POP_RATIO = 0.50f;

        /// <summary>
        /// 大区面积下限（**绝对值**，与地图大小无关）。
        ///
        /// ═══ 为什么不再用「全图比例」═══
        ///
        /// 旧公式 max(全图/50, 20000) 有两个致命问题：
        ///
        ///   ① 地图越大要求越苛刻
        ///      182 万格陆地 → 下限 36441 格
        ///      结果：自然边界产生的 456 个区域，绝大多数小于此值，
        ///            全被 MergeTooSmall 合并 → 最终只剩 2 块
        ///
        ///   ② 小地图直接被卡死
        ///      2 万格小地图 → 下限 20000 = 整张图，永远只能有 1 块
        ///
        /// ═══ 新定义：按「能容纳多少城市」═══
        ///
        /// 游戏建城要求 tiles_with_ground ≥ 64（见 canStartCityHere）。
        /// 5000 格 ≈ 78 个城市的地盘，足够构成一个有实际意义的区域，
        /// 又不会小到无意义。
        ///
        /// 这个值**不随地图缩放**：
        ///   · 2 万格小地图 → 至少能分 4 块
        ///   · 182 万格大地图 → 自然边界产生的中等区域能保留
        /// ═══
        /// </summary>
        public const int MIN_REGION_LAND = 5000;

        /// <summary>
        /// 计算本局的大区面积下限。
        ///
        /// 现在是**绝对值 5000**，与地图大小无关。
        /// 对极小的地图做保护：不超过陆地面积的 1/4（否则整图只能有 1 块）。
        /// </summary>
        /// <summary>
        /// 称帝资格的面积判定（双门槛，满足其一即可）。
        ///
        ///   面积 ≥ 20000 格             → 合格
        ///   面积 ≥ 全图陆地 × 1/15      → 合格
        ///
        /// 两项都不满足 → 不合格。
        /// </summary>
        public static bool QualifiesByArea(int pLand, int pWorldLand)
        {
            if (pLand <= 0) return false;

            // 门槛一：绝对面积
            if (pLand >= MIN_AREA_ABS) return true;

            // 门槛二：相对比例
            if (pWorldLand > 0 && pLand >= pWorldLand * MIN_AREA_RATIO) return true;

            return false;
        }

        public static int MinRegionLand(int pWorldLand)
        {
            int abs = MIN_REGION_LAND;

            // 小地图保护：下限不超过陆地的 1/4，保证至少能分出几块
            int cap = Mathf.Max(1, pWorldLand / 4);
            return Mathf.Min(abs, cap);
        }

        /// <summary>
        /// 计算本局的目标大区数量（对数增长）。
        ///
        /// ═══ 为什么用对数而不是除法 ═══
        ///
        /// 之前的 `A / 50000` 是线性的，问题在于：
        ///   2048×2048 地图会算出 84 块，把大片地理连通的区域强行切碎，
        ///   完全违背「大区」的本意。
        ///
        /// 对数增长更符合直觉：
        ///   · 小地图：块数少，保持完整（几百格的小地图就 2-3 块）
        ///   · 大地图：块数缓慢增长，单块面积随地图扩大而增大
        ///
        /// ═══ 标定 ═══
        ///
        /// 锚点：2048×2048 地图（实测陆地 182 万格）→ 25 块
        ///
        ///   N = 2 + k · ln(A / 50000)
        ///   25 = 2 + k · ln(1822000/50000)  =>  k ≈ 6.4
        ///
        /// 曲线实测：
        ///    2 万格 →  2 块（每块  1 万）
        ///   10 万格 →  6 块（每块 1.7 万）
        ///   20 万格 → 11 块（每块 1.8 万）
        ///   40 万格 → 15 块（每块 2.7 万）
        ///   80 万格 → 20 块（每块 4.0 万）
        ///  182 万格 → 25 块（每块 7.3 万）
        ///  400 万格 → 30 块（每块 13 万）
        /// </summary>
        public static int TargetRegionCount(int pWorldLand)
        {
            if (pWorldLand <= 0) return 2;

            const float A0 = 50000f;      // 起点面积
            const float K = 6.4f;         // 增长系数
            const int BASE = 2;           // 最小块数

            double n = BASE + K * Math.Log(pWorldLand / A0);
            int result = (int)Math.Round(n);

            return Mathf.Clamp(result, 2, 40);   // 上限 40，避免极端地图切得过碎
        }

        /// <summary>软屏障穿越代价倍数：走一格沙漠相当于走 N 格平地。</summary>
        private const float SOFT_COST = 6f;

        /// <summary>超过这个面积的块需要再切分（超过全图 30%）。</summary>
        private const float SPLIT_THRESHOLD = 0.30f;

        /// <summary>
        /// 碎片并入最近大区的最大切比雪夫距离（格子数）。
        /// 超过此距离的碎片只能独立存在，且永远无法称帝。
        /// </summary>
        public const int ANNEX_MAX_CHEBYSHEV = 10;

        /// <summary>一个大区的描述。</summary>
        public sealed class Area
        {
            public int id;
            public List<WorldTile> tiles = new List<WorldTile>();
            /// <summary>该大区的可通行陆地格数（含并入的碎片）。</summary>
            public int land;
            /// <summary>是否达到面积门槛（只有合格大区才能作为称帝分母）。</summary>
            public bool qualifies;
            /// <summary>自动生成的中文名。</summary>
            public string name = string.Empty;
            /// <summary>
            /// 名字是否已「锁定」（沿用上一次划分的同名大区）。
            ///
            /// 地形变化会触发整图重划分，若每次都从头命名，
            /// 哪怕某块地盘几乎没变也会换名字，玩家会觉得地图整体改了。
            /// 重划分后按瓦片重叠率把旧名延续下来，锁定的名字不再被 NameByCities 覆盖。
            /// </summary>
            public bool nameLocked;
            /// <summary>质心（用于方位判定与显示）。</summary>
            public int centroidX, centroidY;
            /// <summary>该区主要地形（用于命名）。</summary>
            public TerrainKind terrain = TerrainKind.Mixed;
            /// <summary>是否为孤岛（四周全水）。</summary>
            public bool isIsland;

            // ── 碎片合并相关 ──

            /// <summary>本区自身原始陆地格数（不含并入的碎片）。</summary>
            public int ownLand;
            /// <summary>并入本区的小碎片（这些碎片的地理归属是本区）。</summary>
            public List<Area> annexed = new List<Area>();
            /// <summary>并入进来的碎片格数合计。</summary>
            public int annexedLand;
            /// <summary>
            /// 本块是否是被并入的碎片。
            /// true = 这是个碎片，它的地域已归属 pOwner。
            /// </summary>
            public bool isFragment;
            /// <summary>碎片所属的大区（isFragment 时有值）。</summary>
            public Area owner;
            /// <summary>碎片与大区主体的切比雪夫距离（并入时记录）。</summary>
            public int annexDistance;

            /// <summary>
            /// tile_id 缓存（供 FindAreaOfRaw 做 O(1) 归属判定）。
            /// 首次使用时构建，大区数据变动后需置 null 重建。
            /// </summary>
            public HashSet<int> _tileIdCache;

            /// <summary>
            /// 大区内的智慧人口合计（称帝判定的分母）。
            /// 由 EnsurePopulation 按需计算。
            /// </summary>
            public int population;
            /// <summary>人口是否需要重算。</summary>
            public bool populationDirty = true;

            // ── 地图填色相关 ──

            /// <summary>本大区覆盖的 TileZone 集合（主体 + 并入碎片，用于地图填色）。</summary>
            public HashSet<TileZone> zones = new HashSet<TileZone>();
            /// <summary>地图显示用颜色。</summary>
            public Color mapColor = Color.white;
            /// <summary>各区的主要城市数（用于详情面板）。</summary>
            public int cityCount;
            /// <summary>各区的王国数。</summary>
            public int kingdomCount;
            /// <summary>区内是否已有国家（用户要求：有国家才启用）。</summary>
            public bool enabled;
            /// <summary>这块地是否足以建城（太小的陆地不划成大区）。</summary>
            public bool buildable;
            /// <summary>区内「可建城」格数（游戏原生判定）。</summary>
            public int buildableLand;
            /// <summary>区内主要城市名（用于命名）。</summary>
            public List<string> cityNames = new List<string>();
        }

        /// <summary>地形类型，用于命名。</summary>
        public enum TerrainKind
        {
            Mixed,      // 混合
            Desert,     // 沙漠
            Grass,      // 草原/平原
            Forest,     // 森林
            Ice,        // 冰原
            Swamp,      // 沼泽
            Mountain,   // 多山
            Mystic      // 特殊（魔法/菌类等）
        }

        // ═══════════ 屏障判定 ═══════════

        /// <summary>水域（海洋/内海/湖泊）—— 硬屏障。</summary>
        public static bool IsWater(WorldTile pTile)
        {
            if (pTile == null) return true;
            try { return pTile.is_liquid; }
            catch { return true; }
        }

        /// <summary>
        /// 是否「海洋」（深海/近海）。
        /// WorldBox 里所有水域的 ocean 标志都是 true，无法据此区分湖海。
        /// 改用连通性判定：见 <see cref="FindInlandWater"/>。
        /// </summary>
        public static bool IsOcean(WorldTile pTile)
        {
            if (pTile == null) return false;
            try { return pTile.is_liquid; }
            catch { return false; }
        }

        /// <summary>
        /// 找出「内陆水域」（不与地图边缘连通的封闭水体，即湖泊/池塘）。
        ///
        /// 判定方法：从地图边缘的所有水域格做 BFS，能到达的都是"海洋"；
        /// 剩下没被访问到的水域，就是被陆地完全包围的内陆湖。
        ///
        /// 返回：内陆水域格的集合。
        /// </summary>
        public static HashSet<WorldTile> FindInlandWater(WorldTile[,] pMap, int pW, int pH)
        {
            var inland = new HashSet<WorldTile>();
            if (pMap == null || pW <= 0 || pH <= 0) return inland;

            var isOcean = new bool[pW, pH];
            var visited = new bool[pW, pH];
            var queue = new Queue<int>();   // 编码 x + y*pW

            // 从四边播种
            for (int x = 0; x < pW; x++)
            {
                SeedFlood(pMap, pW, pH, x, 0, isOcean, visited, queue);
                SeedFlood(pMap, pW, pH, x, pH - 1, isOcean, visited, queue);
            }
            for (int y = 0; y < pH; y++)
            {
                SeedFlood(pMap, pW, pH, 0, y, isOcean, visited, queue);
                SeedFlood(pMap, pW, pH, pW - 1, y, isOcean, visited, queue);
            }

            // BFS 扩散到所有连通水域
            while (queue.Count > 0)
            {
                int code = queue.Dequeue();
                int cx = code % pW;
                int cy = code / pW;

                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int nx = cx + dx, ny = cy + dy;
                        if (nx < 0 || ny < 0 || nx >= pW || ny >= pH) continue;
                        if (visited[nx, ny]) continue;

                        WorldTile nb = pMap[nx, ny];
                        if (nb == null || !nb.is_liquid) continue;

                        visited[nx, ny] = true;
                        isOcean[nx, ny] = true;
                        queue.Enqueue(nx + ny * pW);
                    }
                }
            }

            // 未被访问到的水域 = 内陆湖
            for (int y = 0; y < pH; y++)
            {
                for (int x = 0; x < pW; x++)
                {
                    WorldTile t = pMap[x, y];
                    if (t == null || !t.is_liquid) continue;
                    if (visited[x, y]) continue;
                    inland.Add(t);
                }
            }

            return inland;
        }

        private static void SeedFlood(WorldTile[,] pMap, int pW, int pH, int pX, int pY,
                                      bool[,] pIsOcean, bool[,] pVisited, Queue<int> pQueue)
        {
            if (pX < 0 || pY < 0 || pX >= pW || pY >= pH) return;
            if (pVisited[pX, pY]) return;

            WorldTile t = pMap[pX, pY];
            if (t == null || !t.is_liquid) return;

            pVisited[pX, pY] = true;
            pIsOcean[pX, pY] = true;
            pQueue.Enqueue(pX + pY * pW);
        }

        /// <summary>
        /// 把湖泊归属到接壤大区。
        ///
        /// 规则（用户指定）：
        ///   · 整个湖泊被同一个大区包围 → 归给那个大区
        ///   · 被多个大区接壤            → 按接触格数加权分配
        ///     （即：每个湖泊格归给它接壤最多的大区）
        ///
        /// 实现：对每个湖泊格，统计四邻大区编号，取出现最多的；
        /// 多轮扩散直到所有湖泊格都有归属，保证整片湖泊被染色。
        /// </summary>
        /// <summary>
        /// 把湖泊格归给接壤大区。
        ///
        /// ═══ 性能重写 ═══
        /// 旧实现：64 轮 × 全图 419 万格 × 每格 81 次邻域检查 = 约 210 亿次运算。
        /// 这就是 825ms 的来源，也是卡顿主因。
        ///
        /// 新实现：一次多源 BFS。
        ///   把「已有归属的陆地格」当种子，向湖泊扩散。
        ///   BFS 天然按距离由近及远，每个湖泊格只会被赋值一次 → O(n)。
        ///
        /// 规则不变：
        ///   · 湖泊被单一包围 → 全部归它
        ///   · 多区接壤 → 接触多的一方先扩散到，自然获胜
        /// </summary>
        /// <summary>
        /// 把湖泊格归给接壤大区（一次多源 BFS）。
        ///
        /// ═══ 坐标系说明 ═══
        ///   pIdArea 是按「纹理像素」索引的（尺寸 texW × texH）
        ///   pMap    是按「地图格」索引的（尺寸 mapW × mapH）
        ///   两者可能不同（纹理 256，地图 2048），必须分别换算。
        /// </summary>
        public static void AssignLakes(List<Area> pAreas, int[] pIdArea,
                                       int pTexW, int pTexH,
                                       WorldTile[,] pMap, int pMapW, int pMapH,
                                       HashSet<WorldTile> pInland, ref int pAssigned)
        {
            if (pAreas == null || pIdArea == null || pMap == null || pInland == null) return;
            if (pInland.Count == 0) return;

            float scaleX = (float)pTexW / pMapW;
            float scaleY = (float)pTexH / pMapH;

            var queue = new Queue<int>(pInland.Count * 2);

            // 种子：所有已归属的纹理像素
            for (int i = 0; i < pIdArea.Length; i++)
            {
                if (pIdArea[i] != 0) queue.Enqueue(i);
            }

            if (queue.Count == 0) return;

            // 一次 BFS 扩散进湖泊
            while (queue.Count > 0)
            {
                int id = queue.Dequeue();
                int cx = id % pTexW;
                int cy = id / pTexW;
                int owner = pIdArea[id];

                for (int k = 0; k < 4; k++)
                {
                    int nx = cx + (k == 0 ? -1 : k == 1 ? 1 : 0);
                    int ny = cy + (k == 2 ? -1 : k == 3 ? 1 : 0);
                    if (nx < 0 || ny < 0 || nx >= pTexW || ny >= pTexH) continue;

                    int nid = ny * pTexW + nx;
                    if (pIdArea[nid] != 0) continue;

                    // 换算回地图格坐标，判断是不是内陆水域
                    int mx = Mathf.FloorToInt(nx / scaleX);
                    int my = Mathf.FloorToInt(ny / scaleY);
                    if (mx < 0 || my < 0 || mx >= pMapW || my >= pMapH) continue;

                    WorldTile t = pMap[mx, my];
                    if (t == null) continue;
                    if (!pInland.Contains(t)) continue;   // 只吃内陆水域

                    pIdArea[nid] = owner;
                    pAssigned++;
                    queue.Enqueue(nid);
                }
            }
        }

        /// <summary>高山 —— 硬屏障（用户选定：只有 High 才切断）。</summary>
        public static bool IsHighMountain(WorldTile pTile)
        {
            if (pTile == null) return false;
            try { return pTile.main_type.rank_type == TileRank.High; }
            catch { return false; }
        }

        /// <summary>丘陵 / 低山 —— 软屏障。</summary>
        public static bool IsHill(WorldTile pTile)
        {
            if (pTile == null) return false;
            try { return pTile.main_type.rank_type == TileRank.Low; }
            catch { return false; }
        }

        /// <summary>沙漠/荒原/沙地 —— 软屏障（用户选定：算软屏障）。</summary>
        public static bool IsDesert(WorldTile pTile)
        {
            if (pTile == null) return false;
            try
            {
                HashSet<BiomeTag> tags = pTile.main_type.biome_tags;
                if (tags != null)
                {
                    if (tags.Contains(BiomeTag.Desert)) return true;
                    if (tags.Contains(BiomeTag.Wasteland)) return true;
                    if (tags.Contains(BiomeTag.Sand)) return true;
                    if (tags.Contains(BiomeTag.Rocklands)) return true;
                }
                return false;
            }
            catch { return false; }
        }

        /// <summary>主判定：这个格子是不是「可通行的陆地」（能算进大区面积）。</summary>
        /// <summary>
        /// 这个格子是否是「可建城的陆地」。
        ///
        /// ═══ 游戏真实判定（来自 TileZone.canStartCityHere + CityPlaceFinder）═══
        ///
        ///   canStartCityHere():
        ///     · 已有城               → 不能
        ///     · tiles_with_ground<64 → 不能（陆地不足）
        ///     · 有丘陵               → 不能
        ///     · 其余                 → 能
        ///
        ///   prepareBasicZones() 额外要求：
        ///     · 所在岛（连通陆块）≥ 300 格
        ///
        /// ═══ 重要 ═══
        ///
        /// 荒漠、冰原、沼泽**都可以建城**（只要对应的亚种能在那里定居）。
        /// 只有「完全无法承载任何城市」的格子才排除。
        ///
        /// 不能用 zone._good_for_new_city —— 那是建城时的动态标记，
        /// 含有「已有城则 false」的反向逻辑，会把已建城的地方错误排除。
        /// ═══
        /// </summary>
        public static bool IsBuildableLand(WorldTile pTile)
        {
            if (pTile == null) return false;
            try
            {
                if (pTile.is_liquid) return false;
                return isBasicCityGround(pTile);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>canStartCityHere 的地形部分（不含「已有城」这条）。</summary>
        private static bool isBasicCityGround(WorldTile pTile)
        {
            if (pTile == null) return false;
            try
            {
                if (pTile.is_liquid) return false;
                if (pTile.main_type.rank_type != TileRank.Nothing) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 划分用的「可通行陆地」判定。
        ///
        /// ═══ 重要变更：高山不再切断连通 ═══
        ///
        /// 之前把 `TileRank.High` 当硬边界，结果大地图上 93 万格高山
        /// 把陆地切成了 1032 个碎块，后续切分必然卡死。
        ///
        /// 现实地理也是这样：喜马拉雅山并没有把亚洲切成无数的独立洲，
        /// 它只是一条难越过的**软边界**（影响切分位置，不切断连通）。
        ///
        /// 所以现在：
        ///   · 只有**水域**才是硬屏障
        ///   · 高山/丘陵/沙漠都是软屏障，体现在 Dijkstra 的穿越代价里
        /// ═══
        /// </summary>
        public static bool IsPassableLand(WorldTile pTile)
        {
            if (pTile == null) return false;
            try
            {
                if (pTile.is_liquid) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>这个格子的穿越代价（软屏障 > 1）。</summary>
        private static float TileCost(WorldTile pTile)
        {
            try
            {
                if (IsHill(pTile)) return SOFT_COST;
                if (IsDesert(pTile)) return SOFT_COST;
                return 1f;
            }
            catch
            {
                return 1f;
            }
        }

        // ═══════════ 地形识别 ═══════════

        /// <summary>根据 biome 标签判断地形类型。</summary>
        public static TerrainKind ClassifyTerrain(WorldTile pTile)
        {
            if (pTile == null) return TerrainKind.Mixed;
            try
            {
                HashSet<BiomeTag> tags = pTile.main_type.biome_tags;
                if (tags == null) return TerrainKind.Mixed;

                if (tags.Contains(BiomeTag.Desert) || tags.Contains(BiomeTag.Wasteland) ||
                    tags.Contains(BiomeTag.Sand)) return TerrainKind.Desert;
                if (tags.Contains(BiomeTag.Permafrost)) return TerrainKind.Ice;
                if (tags.Contains(BiomeTag.Swamp)) return TerrainKind.Swamp;
                if (tags.Contains(BiomeTag.Jungle) || tags.Contains(BiomeTag.Birch) ||
                    tags.Contains(BiomeTag.Maple)) return TerrainKind.Forest;
                if (tags.Contains(BiomeTag.Rocklands) || tags.Contains(BiomeTag.Hills))
                    return TerrainKind.Mountain;
                if (tags.Contains(BiomeTag.Enchanted) || tags.Contains(BiomeTag.Mushroom) ||
                    tags.Contains(BiomeTag.Corrupted) || tags.Contains(BiomeTag.Crystal) ||
                    tags.Contains(BiomeTag.Infernal) || tags.Contains(BiomeTag.Garlic) ||
                    tags.Contains(BiomeTag.Candy) || tags.Contains(BiomeTag.Lemon) ||
                    tags.Contains(BiomeTag.Singularity) || tags.Contains(BiomeTag.Celestial) ||
                    tags.Contains(BiomeTag.Paradox) || tags.Contains(BiomeTag.Solitude))
                    return TerrainKind.Mystic;
                if (tags.Contains(BiomeTag.Green) || tags.Contains(BiomeTag.Savanna) ||
                    tags.Contains(BiomeTag.Flower) || tags.Contains(BiomeTag.Clover) ||
                    tags.Contains(BiomeTag.Field) || tags.Contains(BiomeTag.Soil))
                    return TerrainKind.Grass;
            }
            catch
            {
            }
            return TerrainKind.Mixed;
        }

        // ═══════════ 主入口 ═══════════

        /// <summary>全图陆地格数（与宗法制 WorldLand 同口径）。</summary>
        public static int WorldLand()
        {
            try
            {
                if (World.world == null || World.world.zone_calculator == null) return 0;
                List<TileZone> zones = World.world.zone_calculator.zones;
                if (zones == null) return 0;
                int total = 0;
                for (int i = 0; i < zones.Count; i++)
                {
                    TileZone z = zones[i];
                    if (z != null) total += z.tiles_with_ground;
                }
                return total;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>划分全图所有地理大区，返回按陆地面积降序的列表。</summary>
        /// <summary>
        /// 划分全图地理大区（v7 —— 地形驱动，不追求固定块数）。
        ///
        /// ═══ 设计哲学（用户确认）═══
        ///
        /// 块数不是硬要求。地形决定切几块：
        ///   · 一整块均匀平原 → 就是 1 块（现实中不会有 25 个洲共享一片草原）
        ///   · 有山脉、沙漠、海岸的地方 → 沿这些边界自然切开
        ///
        /// ═══ 算法 ═══
        ///
        /// 阶段1：水域分割（硬边界）
        ///     按 is_liquid 做连通块 → 得到「陆块」
        ///
        /// 阶段2：计算边界强度
        ///     每格 = 8 邻域的地形突变代价之和
        ///     山脉 20 / 丘陵 5 / 沙漠转移 8 / 温带-热带森林 9 / 窄陆地 15 / 海岸 100
        ///
        /// 阶段3：提取边界带
        ///     强度 > 全图 P90 分位的格子 = 边界带
        ///     对边界带做膨胀（让断裂自然衔接）
        ///
        /// 阶段4：按边界带分组
        ///     非边界格做 BFS，不跨越边界带
        ///     → 每组就是一个「自然大区」
        ///
        /// 阶段5：合并与补充
        ///     · 小于面积下限的块 → 并入邻近大块
        ///     · 超过全图 25% 的大块 → 在其内部补充切分（按到边缘距离）
        /// ═══
        /// </summary>
        // ═══════════ 全局唯一数据源 ═══════════
        //
        // ═══ 为什么需要 ═══
        //
        // 之前有 3 个独立入口各自调 Divide()：
        //   · GeoRegionMapPainter      （显示大区，地图着色）
        //   · GeoRegionImperialPatch   （天下大区，称帝判定）
        //   · MultiEmperorSystem       （多帝系统）
        //
        // 每次都重新划分 → 结果可能不同 → **三处显示的划分不一致**。
        //
        // ═══ 解决 ═══
        //
        // 用一个静态缓存作为唯一真相：
        //   · 所有入口都通过 GeoRegion.GetShared(worldLand) 取
        //   · 缓存按「世界指纹 + 陆地面积」判定是否失效
        //   · 强制刷新走 InvalidateShared()
        // ═══

        private static List<Area> _shared;
        private static int _sharedLand;
        private static int _sharedWorldHash;
        /// <summary>世界身份（地图引用 + 尺寸，不含地形）。换存档时变化，地形改动时不变。</summary>
        private static int _sharedWorldId;
        /// <summary>上次真正执行 Divide 的时刻，用于地形抖动节流。</summary>
        private static float _lastRebuildTime = -9999f;
        /// <summary>地形变化导致的重建最小间隔（秒）。</summary>
        private const float TERRAIN_REBUILD_INTERVAL = 5f;

        /// <summary>
        /// 取得全局共享的大区划分（所有入口必须用这个）。
        ///
        /// 若缓存有效直接返回；否则重新划分并缓存。
        /// </summary>
        public static List<Area> GetShared(int pWorldLand)
        {
            if (pWorldLand <= 0) return _shared ?? new List<Area>();

            int hash = ComputeWorldFingerprint();
            int worldId = ComputeWorldId();

            if (_shared != null && _shared.Count > 0)
            {
                if (_sharedLand == pWorldLand && _sharedWorldHash == hash)
                    return _shared;                     // 完全命中

                // 陆地格数没变、只是地形变了 → 节流。
                // 否则火焰/植被/岩浆这类每秒都在变的地形会让整图重划分反复跑。
                if (_sharedLand == pWorldLand && _sharedWorldId == worldId
                    && Time.realtimeSinceStartup - _lastRebuildTime < TERRAIN_REBUILD_INTERVAL)
                    return _shared;
            }

            ExtLog.Info($"GeoRegion: 重建共享大区（陆地 {pWorldLand}，指纹 {hash}）");

            List<Area> previous = _shared;          // 旧划分，用于沿用名字
            bool sameWorld = previous != null && previous.Count > 0 && _sharedWorldId == worldId;

            _shared = Divide(pWorldLand);
            _sharedLand = pWorldLand;
            _sharedWorldHash = hash;
            _sharedWorldId = worldId;
            _lastRebuildTime = Time.realtimeSinceStartup;

            // 名称沿用：只有「同一个世界」才有意义。
            // 换存档时 tile_id 可能与旧世界重合，沿用会张冠李戴。
            if (sameWorld)
                CarryOverNames(previous, _shared);

            // ★ 必须在这里补齐统计。
            //
            // Divide 产出的 Area 只有几何信息，cityCount / kingdomCount 全是 0。
            // 以前只有地图绘制的 BuildAreas 会调 CountPolities，
            // 于是 GetShared 一旦在别处触发重划分（地形改动、换图），
            // 返回的大区「区内无国家」——称帝判定直接被否决。
            //
            // 放在这里之后，任何调用 GetShared 的地方拿到的都是完整数据。
            CountPolities(_shared);
            MarkEnabled(_shared);

            return _shared;
        }

        /// <summary>世界身份：只取地图对象引用与尺寸，不含地形。</summary>
        private static int ComputeWorldId()
        {
            try
            {
                MapBox m = World.world;
                if (m == null) return 0;
                WorldTile[,] tmap = m.tiles_map;
                if (tmap == null) return 0;

                unchecked
                {
                    int h = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(tmap);
                    h = h * 397 ^ tmap.GetLength(0);
                    h = h * 397 ^ tmap.GetLength(1);
                    return h;
                }
            }
            catch { return 0; }
        }

        /// <summary>
        /// 名称沿用：把上一次划分里「地盘没怎么变」的大区名字继承下来。
        ///
        /// ═══ 为什么需要 ═══
        ///
        /// 地形一变（造陆/沉没）就会整图重划分，而 Area.id 是顺序重新编号的，
        /// NameByCities 又从「区内第一座城」重新算名字——
        /// 于是哪怕某块大区只是边界挪了几格，名字也会变成别的。
        ///
        /// 这里按瓦片重叠率配对：新大区里有 ≥60% 的格子来自同一个旧大区，
        /// 就认为「还是那块地方」，沿用旧名并锁定。
        /// 没配上的才是真正的新大区，交给 NameByCities 起名。
        /// ═══
        /// </summary>
        private static void CarryOverNames(List<Area> pOld, List<Area> pNew)
        {
            try
            {
                // 旧瓦片 → 旧大区（碎片已并入 owner 的也算进 owner，保证归属连续）
                var oldOwner = new Dictionary<int, Area>();
                foreach (Area a in pOld)
                {
                    if (a == null || a.tiles == null) continue;
                    Area target = a.isFragment && a.owner != null ? a.owner : a;
                    for (int i = 0; i < a.tiles.Count; i++)
                    {
                        WorldTile t = a.tiles[i];
                        if (t == null || t.data == null) continue;
                        oldOwner[t.data.tile_id] = target;
                    }
                }

                if (oldOwner.Count == 0) return;

                int carried = 0;
                var takenNames = new HashSet<string>();

                foreach (Area na in pNew)
                {
                    if (na == null || na.isFragment || na.tiles == null || na.tiles.Count == 0) continue;

                    // 统计重合
                    Dictionary<Area, int> tally = null;
                    for (int i = 0; i < na.tiles.Count; i++)
                    {
                        WorldTile t = na.tiles[i];
                        if (t == null || t.data == null) continue;

                        Area oa;
                        if (!oldOwner.TryGetValue(t.data.tile_id, out oa) || oa == null) continue;

                        if (tally == null) tally = new Dictionary<Area, int>();
                        int c;
                        tally.TryGetValue(oa, out c);
                        tally[oa] = c + 1;
                    }

                    if (tally == null) continue;

                    Area best = null;
                    int bestCount = 0;
                    foreach (KeyValuePair<Area, int> kv in tally)
                        if (kv.Value > bestCount) { best = kv.Key; bestCount = kv.Value; }

                    if (best == null || string.IsNullOrEmpty(best.name)) continue;
                    if (takenNames.Contains(best.name)) continue;     // 一个旧名只给一个新区

                    // 重叠率 < 60% → 视为新大区
                    if ((long)bestCount * 10 < (long)na.tiles.Count * 6) continue;

                    na.name = best.name;
                    na.nameLocked = true;
                    takenNames.Add(best.name);
                    carried++;
                }

                if (carried > 0)
                    ExtLog.Info($"GeoRegion: 名称沿用 {carried} 个大区（共 {pNew.Count} 块）");
            }
            catch (Exception e)
            {
                ExtLog.Debug("GeoRegion.CarryOverNames: " + e.Message);
            }
        }

        /// <summary>强制下次重新划分（换图/读档时调用）。</summary>
        public static void InvalidateShared()
        {
            _shared = null;
            _sharedLand = 0;
            _sharedWorldHash = 0;
        }

        /// <summary>世界指纹：换存档/读档时变化，也包含地形，用来判断缓存是否还有效。</summary>
        private static int ComputeWorldFingerprint()
        {
            try
            {
                MapBox m = World.world;
                if (m == null) return 0;

                WorldTile[,] tmap = m.tiles_map;
                if (tmap == null) return 0;

                unchecked
                {
                    int h = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(tmap);
                    h = h * 397 ^ tmap.GetLength(0);
                    h = h * 397 ^ tmap.GetLength(1);

                    // ★ 地形采样：只哈希「地图引用 + 尺寸」的话，
                    //   把森林改成沙漠、平地改成高山（山也是陆地，陆地格数不变）
                    //   都不会触发重划分，大区边界会一直停在旧的样子。
                    //   这里每隔若干格采一个地形 id 混进指纹。
                    h = h * 397 ^ ComputeTerrainSignature(tmap);

                    return h;
                }
            }
            catch { return 0; }
        }

        // 地形采样缓存：GetShared 被多处高频调用，不能每次全图扫
        private static int _terrainSig;
        private static WorldTile[,] _terrainSigMap;
        private static float _terrainSigTime = -9999f;
        private const float TERRAIN_SIG_TTL = 0.5f;

        /// <summary>
        /// 地形签名：按固定步长采样瓦片的地形 id。
        ///
        /// 结果缓存 0.5 秒，避免每帧重复扫描。
        /// 采样会漏掉单个格的改动——对大区边界没有意义，可以接受。
        /// </summary>
        private static int ComputeTerrainSignature(WorldTile[,] pMap)
        {
            if (pMap == null) return 0;

            float now = Time.realtimeSinceStartup;
            if (ReferenceEquals(_terrainSigMap, pMap) && now - _terrainSigTime < TERRAIN_SIG_TTL)
                return _terrainSig;

            int w = pMap.GetLength(0);
            int h = pMap.GetLength(1);
            if (w <= 0 || h <= 0) return 0;

            // 步长自适应：大图放大步长，把采样数控制在 ~16k 以内
            int step = 4;
            int maxDim = Math.Max(w, h);
            if (maxDim > 1024) step = 8;
            if (maxDim > 2048) step = 16;

            unchecked
            {
                int sig = 17;
                for (int x = 0; x < w; x += step)
                {
                    for (int y = 0; y < h; y += step)
                    {
                        WorldTile t = pMap[x, y];
                        int v = 0;
                        if (t != null)
                        {
                            try
                            {
                                if (t.is_liquid) v = -1;
                                else if (t.main_type != null) v = t.main_type.index_id + 1;
                            }
                            catch { v = 0; }
                        }
                        sig = sig * 31 ^ v;
                    }
                }

                _terrainSig = sig;
                _terrainSigMap = pMap;
                _terrainSigTime = now;
                return sig;
            }
        }

        /// <summary>当前共享的大区（可能为 null）。</summary>
        public static List<Area> Shared { get { return _shared; } }

        public static List<Area> Divide(int pWorldLand)
        {
            var __sw = System.Diagnostics.Stopwatch.StartNew();
            var result = new List<Area>();
            if (World.world == null) return result;

            WorldTile[,] allTiles = World.world.tiles_map;
            if (allTiles == null) return result;

            int mapW = allTiles.GetLength(0);
            int mapH = allTiles.GetLength(1);
            if (mapW <= 0 || mapH <= 0) return result;

            ExtLog.Info($"GeoRegion.Divide v7 开始: 地图 {mapW}x{mapH}, worldLand={pWorldLand}");

            // ═══════════ 阶段1：收集所有陆地格 ═══════════
            var landTiles = new List<WorldTile>();
            int n = mapW * mapH;
            var isLand = new bool[n];        // 可通行陆地（非水）
            var strength = new float[n];     // 边界强度

            for (int y = 0; y < mapH; y++)
            {
                for (int x = 0; x < mapW; x++)
                {
                    WorldTile t = allTiles[x, y];
                    if (t == null) continue;
                    if (t.is_liquid) continue;

                    int idx = y * mapW + x;
                    isLand[idx] = true;
                    landTiles.Add(t);
                }
            }

            ExtLog.Info($"GeoRegion: [计时] 收集陆地 {__sw.ElapsedMilliseconds}ms, 共 {landTiles.Count} 格");

            if (landTiles.Count == 0) return result;

            // ═══════════ 阶段2：计算边界强度 ═══════════
            var strengths = new List<float>(landTiles.Count);

            for (int y = 0; y < mapH; y++)
            {
                for (int x = 0; x < mapW; x++)
                {
                    int idx = y * mapW + x;
                    if (!isLand[idx]) continue;

                    WorldTile t = allTiles[x, y];
                    float s = ComputeBoundaryStrength(t, allTiles, mapW, mapH);
                    strength[idx] = s;
                    strengths.Add(s);
                }
            }

            ExtLog.Info($"GeoRegion: [计时] 边界强度 {__sw.ElapsedMilliseconds}ms");

            // ═══════════ 阶段3：确定边界阈值 ═══════════
            //
            // ═══ 修正说明 ═══
            // 原来用 P90，结果 44% 的陆地被判定为边界带（地图上大片海岸线附近
            // 强度都在 160 左右，被 P90 一刀切成"全是边界"）。
            //
            // 改为：
            //   · P97 分位作为基础阈值（最强 3%）
            //   · 绝对下限 60（确保至少有明显地理突变）
            //   · 绝对上限 400（避免被极端值拉高）
            strengths.Sort();
            int pIdx = Mathf.Clamp((int)(strengths.Count * 0.97f), 0, strengths.Count - 1);
            float threshold = strengths[pIdx];

            threshold = Mathf.Max(threshold, 60f);
            threshold = Mathf.Min(threshold, 400f);

            ExtLog.Info($"GeoRegion: 边界阈值 P97={threshold:F1}（强度范围 {strengths[0]:F1}~{strengths[strengths.Count - 1]:F1}）");

            // ═══════════ 阶段4：标记边界格 + 膨胀 ═══════════
            var isBorder = new bool[n];
            int borderCount = 0;

            for (int i = 0; i < n; i++)
            {
                if (!isLand[i]) continue;
                if (strength[i] >= threshold)
                {
                    isBorder[i] = true;
                    borderCount++;
                }
            }

            ExtLog.Info($"GeoRegion: 边界格 {borderCount} 个（占陆地 {borderCount * 100f / landTiles.Count:F1}%）");

            // 膨胀 1 格：让断裂的边界自然衔接
            var borderDilated = new bool[n];
            Array.Copy(isBorder, borderDilated, n);

            for (int y = 0; y < mapH; y++)
            {
                for (int x = 0; x < mapW; x++)
                {
                    int idx = y * mapW + x;
                    if (!isBorder[idx]) continue;

                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = x + dx, ny = y + dy;
                            if (nx < 0 || ny < 0 || nx >= mapW || ny >= mapH) continue;
                            int nidx = ny * mapW + nx;
                            if (isLand[nidx]) borderDilated[nidx] = true;
                        }
                    }
                }
            }

            // ═══════════ 阶段5：按边界带分组 ═══════════
            var visited = new bool[n];
            var rough = new List<Area>();
            var queue = new Queue<int>();
            int nextId = 0;

            for (int y = 0; y < mapH; y++)
            {
                for (int x = 0; x < mapW; x++)
                {
                    int idx = y * mapW + x;
                    if (!isLand[idx] || borderDilated[idx] || visited[idx]) continue;

                    var area = new Area { id = nextId++ };
                    queue.Clear();
                    queue.Enqueue(idx);
                    visited[idx] = true;

                    while (queue.Count > 0)
                    {
                        int cur = queue.Dequeue();
                        int cx = cur % mapW;
                        int cy = cur / mapW;

                        WorldTile t = allTiles[cx, cy];
                        if (t != null)
                        {
                            area.tiles.Add(t);
                            area.land++;
                        }

                        // 4 邻域扩散，不跨越边界带
                        for (int k = 0; k < 4; k++)
                        {
                            int nx = cx + (k == 0 ? -1 : k == 1 ? 1 : 0);
                            int ny = cy + (k == 2 ? -1 : k == 3 ? 1 : 0);
                            if (nx < 0 || ny < 0 || nx >= mapW || ny >= mapH) continue;

                            int nidx = ny * mapW + nx;
                            if (!isLand[nidx] || borderDilated[nidx] || visited[nidx]) continue;

                            visited[nidx] = true;
                            queue.Enqueue(nidx);
                        }
                    }

                    if (area.land > 0) rough.Add(area);
                }
            }

            // 边界带本身也算「无归属土地」，按邻接归给最近的组
            var borderTiles = new List<WorldTile>();
            for (int y = 0; y < mapH; y++)
            {
                for (int x = 0; x < mapW; x++)
                {
                    int idx = y * mapW + x;
                    if (!isLand[idx] || visited[idx]) continue;
                    WorldTile t = allTiles[x, y];
                    if (t != null) borderTiles.Add(t);
                }
            }

            ExtLog.Info($"GeoRegion: [计时] 分组 {__sw.ElapsedMilliseconds}ms, " +
                        $"自然大区 {rough.Count} 个, 边界带待归属 {borderTiles.Count} 格");

            if (rough.Count == 0)
            {
                // 全是边界带 → 退化为一整块
                var whole = new Area { id = nextId++ };
                foreach (WorldTile t in landTiles) { whole.tiles.Add(t); whole.land++; }
                rough.Add(whole);
            }

            // ═══════════ 阶段6：合并与补充切分 ═══════════
            int minRegion = MinRegionLand(pWorldLand);

            // 边界带归属：每个边界格归给最近的有归属格
            AssignBorderTiles(borderTiles, allTiles, mapW, mapH, rough);

            ExtLog.Info($"GeoRegion: [计时] 边界归属 {__sw.ElapsedMilliseconds}ms");

            // 补充切分：超过全图 25% 的大块继续切
            float maxRegion = Mathf.Max(pWorldLand * 0.25f, minRegion * 2f);
            var final = new List<Area>();
            var pending = new Queue<Area>();
            foreach (Area a in rough) pending.Enqueue(a);

            int guard = 0;
            while (pending.Count > 0 && guard++ < 200)
            {
                Area a = pending.Dequeue();

                if (a.land <= maxRegion)
                {
                    final.Add(a);
                    continue;
                }

                // 内部补充切分：切成 k 份（k 由面积决定）
                int k = Mathf.Clamp(Mathf.RoundToInt(a.land / (pWorldLand / 12f)), 2, 6);
                List<Area> pieces = SplitInternally(a, ref nextId, minRegion, k);

                if (pieces.Count <= 1)
                {
                    final.Add(a);
                    continue;
                }

                foreach (Area p in pieces) pending.Enqueue(p);
            }

            // ★ guard 耗尽时，剩余 pending 必须全部收下，否则面积会凭空丢失
            while (pending.Count > 0)
            {
                Area rest = pending.Dequeue();
                if (rest != null && rest.land > 0) final.Add(rest);
            }

            // 诊断：面积分布
            {
                var sizes = new System.Collections.Generic.List<int>();
                foreach (Area a in final) sizes.Add(a.land);
                sizes.Sort();
                int p10 = sizes[sizes.Count / 10];
                int p50 = sizes[sizes.Count / 2];
                int p90 = sizes[sizes.Count * 9 / 10];
                int below = 0;
                foreach (int s in sizes) if (s < minRegion) below++;
                ExtLog.Info($"GeoRegion: [面积分布] {final.Count} 块，minRegion={minRegion} | " +
                            $"P10={p10} P50={p50} P90={p90} 最大={sizes[sizes.Count-1]} | " +
                            $"小于下限的有 {below} 块（{below * 100f / sizes.Count:F0}%）");
            }

            ExtLog.Info($"GeoRegion: [计时] 补充切分 {__sw.ElapsedMilliseconds}ms, 最终 {final.Count} 块");

            // ═══════════ 阶段7：合并过小的块 ═══════════
            MergeTooSmall(final, minRegion);

            ExtLog.Info($"GeoRegion: [计时] 合并小块 {__sw.ElapsedMilliseconds}ms, {final.Count} 块");

            // ═══ 覆盖率校验：总面积必须等于全图陆地 ═══
            {
                long sum = 0;
                foreach (Area a in final) sum += a.land;
                long expect = landTiles.Count;
                long lost = expect - sum;

                string warn = lost > expect * 0.02 ? "  ⚠ 面积大量丢失！" : "";
                ExtLog.Info($"GeoRegion: [覆盖率] 大区合计 {sum} / 全图陆地 {expect} " +
                            $"= {sum * 100f / Math.Max(1, expect):F1}%（丢失 {lost} 格）{warn}");

                // 定位丢失环节
                if (Math.Abs(lost) > expect * 0.02)
                {
                    int inRough = 0;
                    foreach (Area a in rough) inRough += a.land;
                    int borderLeft = 0;
                    foreach (WorldTile t2 in borderTiles) if (t2 != null) borderLeft++;
                    ExtLog.Warn($"GeoRegion: 诊断 分组粗块合计={inRough}, 边界带={borderLeft}, " +
                                $"补充切分后={final.Count}块; 丢失可能在「边界带未归属」或「补充切分」");
                }
            }

            // ═══════════ 阶段8：计算属性 ═══════════
            final.Sort((x, y) => y.land.CompareTo(x.land));

            foreach (Area a in final) ComputeProperties(a, pWorldLand);

            AssignNames(final);
            AssignZoneMembership(final);
            AssignMapColors(final);
            MarkBuildable(final);

            ExtLog.Info($"GeoRegion: [计时] 完成 {__sw.ElapsedMilliseconds}ms, {final.Count} 块");

            return final;
        }

        /// <summary>
        /// 计算一个格子的边界强度。
        ///
        /// 强度高 = 这里可能是大区边界。
        ///
        /// 信号：
        ///   · 水域相邻（海岸线）      +100
        ///   · 高山                     +20
        ///   · 丘陵                     +5
        ///   · 群系转移（查 TerrainCost 表）
        ///   · 窄陆地                   +15
        /// </summary>
        private static float ComputeBoundaryStrength(WorldTile pTile, WorldTile[,] pMap, int pW, int pH)
        {
            if (pTile == null) return 0f;

            float s = 0f;

            try
            {
                WorldTile[] ns = pTile.neighboursAll;
                if (ns == null) return 0f;

                for (int i = 0; i < ns.Length; i++)
                {
                    WorldTile nb = ns[i];

                    if (nb == null)
                    {
                        s += 500f;   // 地图边缘
                        continue;
                    }

                    if (nb.is_liquid)
                    {
                        s += 500f;   // 海岸线：最强边界
                        continue;
                    }

                    // 地形高度突变
                    try
                    {
                        TileRank rk = nb.main_type.rank_type;
                        if (rk == TileRank.High) s += 20f;
                        else if (rk == TileRank.Low) s += 5f;
                    }
                    catch { }

                    // 群系转移
                    TerrainCost.Kind ka = TerrainCost.Classify(pTile);
                    TerrainCost.Kind kb = TerrainCost.Classify(nb);
                    if (ka != kb) s += TerrainCost.VegCost(ka, kb);

                    // 窄陆地
                    if (TerrainCost.IsNarrow(nb)) s += 15f;
                }
            }
            catch { }

            return s;
        }

        /// <summary>
        /// 把边界带的格子归给最近的有归属大区。
        /// 用多源 BFS（从已有归属格出发）。
        /// </summary>
        private static void AssignBorderTiles(List<WorldTile> pBorderTiles, WorldTile[,] pMap,
                                               int pW, int pH, List<Area> pAreas)
        {
            if (pBorderTiles == null || pBorderTiles.Count == 0) return;
            if (pAreas == null || pAreas.Count == 0) return;

            // tile → area 索引
            var owner = new Dictionary<WorldTile, int>(pMap.Length / 2);
            for (int i = 0; i < pAreas.Count; i++)
            {
                if (pAreas[i].tiles == null) continue;
                foreach (WorldTile t in pAreas[i].tiles) owner[t] = i;
            }

            var borderSet = new HashSet<WorldTile>(pBorderTiles);
            var queue = new Queue<WorldTile>();
            var assigned = new Dictionary<WorldTile, int>(pBorderTiles.Count);

            // 种子：所有有归属的陆地格
            for (int y = 0; y < pH; y++)
            {
                for (int x = 0; x < pW; x++)
                {
                    WorldTile t = pMap[x, y];
                    if (t == null || !owner.ContainsKey(t)) continue;
                    queue.Enqueue(t);
                }
            }

            // BFS 扩散进边界带
            while (queue.Count > 0)
            {
                WorldTile cur = queue.Dequeue();
                int o;
                if (!owner.TryGetValue(cur, out o))
                {
                    if (!assigned.TryGetValue(cur, out o)) continue;
                }

                WorldTile[] ns = cur.neighboursAll;
                if (ns == null) continue;

                foreach (WorldTile nb in ns)
                {
                    if (nb == null) continue;
                    if (!borderSet.Contains(nb)) continue;
                    if (assigned.ContainsKey(nb) || owner.ContainsKey(nb)) continue;

                    assigned[nb] = o;
                    queue.Enqueue(nb);
                }
            }

            // 写回
            foreach (KeyValuePair<WorldTile, int> kv in assigned)
            {
                int i = kv.Value;
                if (i < 0 || i >= pAreas.Count) continue;
                pAreas[i].tiles.Add(kv.Key);
                pAreas[i].land++;
            }
        }


        /// <summary>
        /// 内部补充切分：把一个过大的自然大区切成 k 份。
        ///
        /// 使用「到边缘的距离场」：内部最深的位置作为种子。
        /// 这不是纯粹几何切分——它会沿着内部的地形起伏走，
        /// 因为距离场本身受形状（海岸线、边界带）影响。
        /// </summary>
        private static List<Area> SplitInternally(Area pBlock, ref int pNextId, int pMinRegion, int pK)
        {
            var result = new List<Area>();
            if (pBlock == null || pBlock.tiles == null || pBlock.tiles.Count == 0) return result;

            int k = Mathf.Max(2, Mathf.Min(pK, 6));
            int n = pBlock.tiles.Count;

            // 内部网格索引
            var index = new Dictionary<WorldTile, int>(n);
            for (int i = 0; i < n; i++)
            {
                if (pBlock.tiles[i] != null) index[pBlock.tiles[i]] = i;
            }

            // ── 距离场：每格到「非本块」的最短距离（BFS 层数）──
            var dist = new int[n];
            for (int i = 0; i < n; i++) dist[i] = int.MaxValue;

            var q = new Queue<int>();
            for (int i = 0; i < n; i++)
            {
                WorldTile t = pBlock.tiles[i];
                if (t == null) { dist[i] = 0; continue; }

                bool edge = false;
                WorldTile[] ns = t.neighboursAll;
                if (ns != null)
                {
                    foreach (WorldTile nb in ns)
                    {
                        if (nb == null || !index.ContainsKey(nb)) { edge = true; break; }
                    }
                }
                else edge = true;

                if (edge) { dist[i] = 0; q.Enqueue(i); }
            }

            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                WorldTile ct = pBlock.tiles[cur];
                if (ct == null) continue;

                WorldTile[] ns = ct.neighboursAll;
                if (ns == null) continue;

                foreach (WorldTile nb in ns)
                {
                    if (nb == null) continue;
                    int ni;
                    if (!index.TryGetValue(nb, out ni)) continue;
                    if (dist[ni] <= dist[cur] + 1) continue;
                    dist[ni] = dist[cur] + 1;
                    q.Enqueue(ni);
                }
            }

            // ── 种子：距离场最大（最内部）的 k 个，且彼此分散 ──
            var order = new List<int>(n);
            for (int i = 0; i < n; i++) order.Add(i);
            order.Sort((a, b) => dist[b].CompareTo(dist[a]));

            var seeds = new List<int>();
            float area = pBlock.land;
            float gap = Mathf.Sqrt(area / k) * 0.5f;
            float gap2 = gap * gap;

            foreach (int idx in order)
            {
                WorldTile t = pBlock.tiles[idx];
                if (t == null) continue;

                bool ok = true;
                foreach (int s in seeds)
                {
                    WorldTile st = pBlock.tiles[s];
                    if (st == null) continue;
                    float dx = t.x - st.x, dy = t.y - st.y;
                    if (dx * dx + dy * dy < gap2) { ok = false; break; }
                }
                if (ok) seeds.Add(idx);
                if (seeds.Count >= k) break;
            }

            if (seeds.Count < 2) { result.Add(pBlock); return result; }

            // ── 多源 BFS 分配 ──
            var owner = new int[n];
            for (int i = 0; i < n; i++) owner[i] = -1;

            var bq = new Queue<int>();
            for (int i = 0; i < seeds.Count; i++)
            {
                owner[seeds[i]] = i;
                bq.Enqueue(seeds[i]);
            }

            while (bq.Count > 0)
            {
                int cur = bq.Dequeue();
                WorldTile ct = pBlock.tiles[cur];
                if (ct == null) continue;

                WorldTile[] ns = ct.neighboursAll;
                if (ns == null) continue;

                foreach (WorldTile nb in ns)
                {
                    if (nb == null) continue;
                    int ni;
                    if (!index.TryGetValue(nb, out ni)) continue;
                    if (owner[ni] >= 0) continue;
                    owner[ni] = owner[cur];
                    bq.Enqueue(ni);
                }
            }

            // ── 分组 ──
            var buckets = new Dictionary<int, Area>();
            for (int i = 0; i < n; i++)
            {
                WorldTile t = pBlock.tiles[i];
                if (t == null) continue;
                int o = owner[i] < 0 ? 0 : owner[i];
                if (!buckets.TryGetValue(o, out Area a))
                {
                    a = new Area { id = pNextId++ };
                    buckets[o] = a;
                }
                a.tiles.Add(t);
                a.land++;
            }

            var pieces = new List<Area>(buckets.Values);
            pieces.Sort((x, y) => y.land.CompareTo(x.land));
            return pieces;
        }


        /// <summary>标记哪些大区"已启用"（区内有国家）。</summary>
        public static void MarkEnabled(List<Area> pAreas)
        {
            if (pAreas == null) return;
            foreach (Area a in pAreas)
            {
                if (a.isFragment) continue;
                // 不能建城的小陆地一律不启用
                a.enabled = a.buildable && a.kingdomCount > 0;
            }
        }

        // ═══════════ 地图填色支持 ═══════════

        /// <summary>
        /// 给每个主体大区建立 TileZone 集合（含并入碎片）。
        /// 用于地图上的分区填色与点击拾取。
        /// </summary>
        private static void AssignZoneMembership(List<Area> pAreas)
        {
            foreach (Area a in pAreas) a.zones.Clear();

            if (pAreas == null || pAreas.Count == 0) return;

            // ★ 性能优化：用「大区索引数组」代替 Dictionary<WorldTile, Area>
            //   利用 tile_id 做 O(1) 数组索引（游戏保证 tile_id 唯一且连续）。
            //   原来用 Dictionary 查找，百万级 tile × 字典 = 卡顿主因之一。

            int maxTileId = -1;
            try
            {
                WorldTile[] list = World.world != null ? World.world.tiles_list : null;
                if (list != null) maxTileId = list.Length - 1;
            }
            catch { }

            if (maxTileId < 0) return;

            // tile_id → 大区在 pAreas 中的索引（-1 表示无归属）
            var tileArea = new int[maxTileId + 1];
            for (int i = 0; i < tileArea.Length; i++) tileArea[i] = -1;

            // 建立索引
            for (int ai = 0; ai < pAreas.Count; ai++)
            {
                Area a = pAreas[ai];
                if (a == null) continue;

                int ownerIdx = ai;

                // 碎片格的归属跟随宿主
                if (a.isFragment)
                {
                    if (a.owner == null) continue;
                    ownerIdx = pAreas.IndexOf(a.owner);
                    if (ownerIdx < 0) continue;
                }

                if (a.tiles == null) continue;
                for (int i = 0; i < a.tiles.Count; i++)
                {
                    WorldTile t = a.tiles[i];
                    if (t == null || t.data == null) continue;
                    int id = t.data.tile_id;
                    if (id >= 0 && id < tileArea.Length) tileArea[id] = ownerIdx;
                }
            }

            // 遍历 zone，按多数格子归属决定
            if (World.world == null || World.world.zone_calculator == null) return;
            List<TileZone> zones = World.world.zone_calculator.zones;
            if (zones == null) return;

            // 复用同一个计数器数组，避免每个 zone 分配 Dictionary
            var counts = new int[pAreas.Count];

            foreach (TileZone z in zones)
            {
                if (z == null || z.tiles == null) continue;

                // 清零（只清上一次用到的）
                for (int i = 0; i < counts.Length; i++) counts[i] = 0;

                int used = 0;
                for (int i = 0; i < z.tiles.Length; i++)
                {
                    WorldTile t = z.tiles[i];
                    if (t == null || t.data == null) continue;

                    int id = t.data.tile_id;
                    if (id < 0 || id >= tileArea.Length) continue;

                    int owner = tileArea[id];
                    if (owner < 0) continue;

                    if (counts[owner] == 0) used++;
                    counts[owner]++;
                }

                if (used == 0) continue;

                // 取最多的
                int bestIdx = -1, bestCount = 0;
                for (int i = 0; i < counts.Length; i++)
                {
                    if (counts[i] > bestCount) { bestCount = counts[i]; bestIdx = i; }
                }

                if (bestIdx >= 0 && pAreas[bestIdx] != null)
                    pAreas[bestIdx].zones.Add(z);
            }
        }

        /// <summary>给每个主体大区分配一个易区分的颜色。</summary>
        private static void AssignMapColors(List<Area> pAreas)
        {
            // 参考原版国家配色的色相分布，避开过饱和以便看清地形
            Color[] palette =
            {
                new Color(0.85f, 0.33f, 0.33f, 0.55f),  // 红
                new Color(0.33f, 0.62f, 0.85f, 0.55f),  // 蓝
                new Color(0.40f, 0.75f, 0.42f, 0.55f),  // 绿
                new Color(0.88f, 0.68f, 0.28f, 0.55f),  // 金
                new Color(0.72f, 0.45f, 0.82f, 0.55f),  // 紫
                new Color(0.30f, 0.78f, 0.76f, 0.55f),  // 青
                new Color(0.92f, 0.52f, 0.30f, 0.55f),  // 橙
                new Color(0.62f, 0.60f, 0.88f, 0.55f),  // 蓝紫
                new Color(0.78f, 0.80f, 0.35f, 0.55f),  // 黄绿
                new Color(0.90f, 0.45f, 0.65f, 0.55f),  // 粉
                new Color(0.45f, 0.70f, 0.55f, 0.55f),  // 灰绿
                new Color(0.70f, 0.62f, 0.48f, 0.55f),  // 褐
            };

            int idx = 0;
            foreach (Area a in pAreas)
            {
                if (a.isFragment) continue;
                a.mapColor = palette[idx % palette.Length];
                idx++;
            }
        }

        /// <summary>统计每个大区内的城市数与王国数。</summary>
        public static void CountPolities(List<Area> pAreas)
        {
            if (pAreas == null) return;

            foreach (Area a in pAreas)
            {
                a.cityCount = 0;
                a.kingdomCount = 0;
            }

            try
            {
                if (World.world == null || World.world.cities == null) return;

                // 建立「瓦片 → 主体大区」索引
                var tileToArea = new Dictionary<WorldTile, Area>();
                foreach (Area a in pAreas)
                {
                    if (a.isFragment) continue;
                    if (a.tiles != null)
                        foreach (WorldTile t in a.tiles) tileToArea[t] = a;
                }
                foreach (Area a in pAreas)
                {
                    if (!a.isFragment || a.owner == null || a.tiles == null) continue;
                    foreach (WorldTile t in a.tiles) tileToArea[t] = a.owner;
                }

                var kindomsSeen = new Dictionary<Area, HashSet<Kingdom>>();

                foreach (City c in World.world.cities)
                {
                    if (c == null) continue;
                    WorldTile t = null;
                    try { t = c.getTile(); } catch { }
                    if (t == null) continue;

                    if (!tileToArea.TryGetValue(t, out Area owner)) continue;
                    owner.cityCount++;

                    string cname = null;
                    try { cname = c.name; } catch { }
                    if (!string.IsNullOrEmpty(cname))
                        owner.cityNames.Add(cname);

                    Kingdom k = null;
                    try { k = c.kingdom; } catch { }
                    if (k != null)
                    {
                        if (!kindomsSeen.TryGetValue(owner, out HashSet<Kingdom> set))
                        {
                            set = new HashSet<Kingdom>();
                            kindomsSeen[owner] = set;
                        }
                        set.Add(k);
                    }
                }

                foreach (KeyValuePair<Area, HashSet<Kingdom>> kv in kindomsSeen)
                    kv.Key.kingdomCount = kv.Value.Count;
            }
            catch (Exception e)
            {
                ExtLog.Debug("GeoRegion.CountPolities 异常: " + e.Message);
            }
        }

        /// <summary>格子属于哪个大区（用于地图点击拾取）。</summary>
        public static Area AreaAt(List<Area> pAreas, int pX, int pY)
        {
            if (pAreas == null) return null;
            foreach (Area a in pAreas)
            {
                if (a.isFragment) continue;
                if (a.tiles == null) continue;
                for (int i = 0; i < a.tiles.Count; i++)
                {
                    WorldTile t = a.tiles[i];
                    if (t != null && t.x == pX && t.y == pY) return a;
                }
            }
            return null;
        }

        // ═══════════ 碎片并入 ═══════════

        /// <summary>
        /// 把面积低于下限的小块并入相邻最大块。
        ///
        /// 用户规则：大区面积 ≥ max(全图/50, 20000)。
        /// 迭代执行，直到没有小块可并（并入后可能又有个块变小，但只会变大不会变小）。
        /// </summary>
        private static void MergeTooSmall(List<Area> pAreas, int pMinRegion)
        {
            if (pAreas == null || pAreas.Count <= 1) return;
            if (pMinRegion <= 0) return;

            const int MAX_ROUNDS = 40;

            for (int round = 0; round < MAX_ROUNDS; round++)
            {
                var small = new List<Area>();
                var big = new List<Area>();
                foreach (Area a in pAreas)
                {
                    if (a.land < pMinRegion) small.Add(a);
                    else big.Add(a);
                }

                if (small.Count == 0 || big.Count == 0) break;

                // ★ 性能：预先建好所有「大块」的空间索引，只建一次
                //   原来每个碎片都要为每个大块重建一次桶索引，
                //   400 碎片 × N 大块 × 50 万格 = 上亿次操作，必卡死。
                var bigBounds = new List<int[]>(big.Count);   // [minX,minY,maxX,maxY]
                foreach (Area b in big)
                {
                    bigBounds.Add(GetBounds(b));
                }

                int mergedNow = 0;

                foreach (Area s in small)
                {
                    if (s.tiles == null || s.tiles.Count == 0) continue;

                    int[] sb = GetBounds(s);

                    // 用「包围盒中心距离」估算，不逐个格子算切比雪夫距离
                    float scx = (sb[0] + sb[2]) * 0.5f;
                    float scy = (sb[1] + sb[3]) * 0.5f;

                    Area target = null;
                    float bestD = float.MaxValue;

                    for (int bi = 0; bi < big.Count; bi++)
                    {
                        int[] bb = bigBounds[bi];
                        float bcx = (bb[0] + bb[2]) * 0.5f;
                        float bcy = (bb[1] + bb[3]) * 0.5f;

                        float dx = scx - bcx, dy = scy - bcy;
                        float d = dx * dx + dy * dy;
                        if (d < bestD) { bestD = d; target = big[bi]; }
                    }

                    if (target == null) continue;

                    target.tiles.AddRange(s.tiles);
                    target.land += s.land;
                    s.land = 0;
                    s.tiles.Clear();
                    mergedNow++;
                }

                pAreas.RemoveAll(x => x.land <= 0 || x.tiles == null || x.tiles.Count == 0);

                if (mergedNow == 0) break;
            }

            int remainSmall = 0;
            foreach (Area a in pAreas) if (a.land < pMinRegion) remainSmall++;

            ExtLog.Info($"GeoRegion: 大区面积下限 {pMinRegion} 格，合并后剩 {pAreas.Count} 块" +
                        (remainSmall > 0 ? $"（其中 {remainSmall} 块仍不足，独立成小岛）" : ""));
        }

        /// <summary>返回 [minX, minY, maxX, maxY]。</summary>
        private static int[] GetBounds(Area pArea)
        {
            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
            if (pArea != null && pArea.tiles != null)
            {
                for (int i = 0; i < pArea.tiles.Count; i++)
                {
                    WorldTile t = pArea.tiles[i];
                    if (t == null) continue;
                    if (t.x < minX) minX = t.x;
                    if (t.x > maxX) maxX = t.x;
                    if (t.y < minY) minY = t.y;
                    if (t.y > maxY) maxY = t.y;
                }
            }
            if (minX == int.MaxValue) { minX = minY = maxX = maxY = 0; }
            return new int[] { minX, minY, maxX, maxY };
        }

        ///
        /// 规则（用户指定）：
        ///   碎片与某个合格大区的**切比雪夫距离 ≤ ANNEX_MAX_CHEBYSHEV** → 并入最近的那个
        ///   否则 → 保持独立，永远无法称帝（孤岛）
        ///
        /// 切比雪夫距离 = max(|x1-x2|, |y1-y2|)，即棋盘上「斜走也算一步」的距离。
        /// </summary>
        private static void AnnexFragments(List<Area> pAreas, int pWorldLand)
        {
            if (pAreas == null || pAreas.Count == 0) return;

            // ★ 第一步：把小块并入相邻大块，保证「大区面积下限」
            //   （用户指定：max(全图/50, 20000)）
            int minRegion = MinRegionLand(pWorldLand);
            MergeTooSmall(pAreas, minRegion);

            // 1. 先找出「合格大区」作为并入目标
            var targets = new List<Area>();
            foreach (Area a in pAreas)
            {
                a.ownLand = a.land;
                a.annexedLand = 0;
                a.isFragment = false;
                a.owner = null;
                if (QualifiesByArea(a.land, pWorldLand))
                    targets.Add(a);
            }

            // 没有任何合格大区 → 全部独立，无需合并
            if (targets.Count == 0) return;

            // 2. 把不合格的块挑出来，逐个找最近的目标
            var fragments = new List<Area>();
            foreach (Area a in pAreas)
            {
                if (!targets.Contains(a)) fragments.Add(a);
            }
            if (fragments.Count == 0) return;

            foreach (Area frag in fragments)
            {
                if (frag.tiles == null || frag.tiles.Count == 0) continue;

                Area nearest = null;
                int nearestDist = int.MaxValue;

                foreach (Area target in targets)
                {
                    int d = ChebyshevDistance(frag, target);
                    if (d < nearestDist)
                    {
                        nearestDist = d;
                        nearest = target;
                    }
                }

                if (nearest == null) continue;

                if (nearestDist <= ANNEX_MAX_CHEBYSHEV)
                {
                    // 并入
                    frag.isFragment = true;
                    frag.owner = nearest;
                    frag.annexDistance = nearestDist;

                    nearest.annexed.Add(frag);
                    nearest.annexedLand += frag.land;
                    nearest.land += frag.land;

                    ExtLog.Debug($"GeoRegion: 碎片({frag.land}格) 距离{nearestDist} 并入 [{nearest.name}]");
                }
                else
                {
                    // 太远：独立成岛，永远无法称帝
                    frag.isFragment = true;   // 标记为"非主体"
                    frag.owner = null;
                    frag.annexDistance = nearestDist;
                    frag.qualifies = false;

                    ExtLog.Debug($"GeoRegion: 碎岛({frag.land}格) 最近大区距离{nearestDist} > {ANNEX_MAX_CHEBYSHEV}，独立");
                }
            }
        }

        /// <summary>
        /// 两个块之间的切比雪夫距离 = max(|dx|, |dy|)，取各自所有格子配对的最小值。
        ///
        /// 直接 O(n*m) 太慢，用空间哈希加速：把 target 的格子按 16×16 分桶，
        /// 只需检查碎片附近几个桶。
        /// </summary>
        /// <summary>
        /// 两个块的切比雪夫距离（取各自所有格子配对的最小值）。
        ///
        /// ═══ 性能优化 ═══
        /// 原实现每次调用都重建 B 的桶索引（遍历 B 的全部格子）。
        /// 在「400 个碎片 × 几十个大块 × 40 轮」的场景下，
        /// 这等于上亿次操作，是卡死主因。
        ///
        /// 优化：
        ///   · 先用**包围盒**快速判断：若两个包围盒相距很远，
        ///     直接返回包围盒距离（下界），不必进入逐格循环。
        ///   · 只有包围盒接近时才做精确计算。
        /// ═══
        /// </summary>
        private static int ChebyshevDistance(Area pA, Area pB)
        {
            if (pA == null || pB == null) return int.MaxValue;
            if (pA.tiles == null || pA.tiles.Count == 0) return int.MaxValue;
            if (pB.tiles == null || pB.tiles.Count == 0) return int.MaxValue;

            // ── 包围盒快速估算 ──
            int[] ba = GetBounds(pA);
            int[] bb = GetBounds(pB);

            int gx = ba[0] > bb[2] ? ba[0] - bb[2] : (bb[0] > ba[2] ? bb[0] - ba[2] : 0);
            int gy = ba[1] > bb[3] ? ba[1] - bb[3] : (bb[1] > ba[3] ? bb[1] - ba[3] : 0);

            // 包围盒相距超过 64 → 不可能有更近的逐格距离，直接用包围盒距离
            if (gx > 64 || gy > 64) return Mathf.Max(gx, gy);

            // ── 精确计算（只在小范围内）──
            const int BUCKET = 16;

            var buckets = new Dictionary<long, List<WorldTile>>();
            foreach (WorldTile t in pB.tiles)
            {
                long key = BucketKey(t.x / BUCKET, t.y / BUCKET);
                if (!buckets.TryGetValue(key, out List<WorldTile> list))
                {
                    list = new List<WorldTile>();
                    buckets[key] = list;
                }
                list.Add(t);
            }

            int best = int.MaxValue;

            foreach (WorldTile t in pA.tiles)
            {
                int bx = t.x / BUCKET;
                int by = t.y / BUCKET;

                for (int ox = -4; ox <= 4; ox++)
                {
                    for (int oy = -4; oy <= 4; oy++)
                    {
                        if (!buckets.TryGetValue(BucketKey(bx + ox, by + oy), out List<WorldTile> list))
                            continue;

                        foreach (WorldTile o in list)
                        {
                            int dx = t.x - o.x;
                            int dy = t.y - o.y;
                            if (dx < 0) dx = -dx;
                            if (dy < 0) dy = -dy;
                            int d = dx > dy ? dx : dy;
                            if (d < best) best = d;
                        }
                    }
                }

                if (best == 0) break;   // 已接触
            }

            return best;
        }

        private static long BucketKey(int pX, int pY)
        {
            // 简单组合，偏移避免负数冲突
            return ((long)(pX + 100000) << 20) | (long)(pY + 100000);
        }
        /// <summary>
        /// 把一个大块切成若干子块（v3 —— 以生物群系为主，丘陵/沙漠为辅）。
        ///
        /// ═══ 设计 ═══
        ///
        /// 现实地理的「洲」不是靠坐标象限切的，而是沿自然分界：
        ///   喜马拉雅分南亚/东亚、撒哈拉分北非/西非、乌拉尔分欧/亚。
        ///
        /// 游戏里对应的就是 biome（生物群系）：
        ///   森林连片、草原连片、沙漠连片……
        ///   不同群系的过渡带 = 天然的大区边界。
        ///
        /// ═══ 算法 ═══
        ///
        ///  1. 统计块内所有格子的群系（biome_id），凝聚成若干「群系簇」
        ///  2. 每个群系簇取一个种子点（该簇几何中心附近）
        ///  3. 多源 BFS 区域生长：每格归给它最近的种子
        ///     距离按「穿越代价」加权：
        ///       平地   1
        ///       丘陵   4
        ///       沙漠   6
        ///       跨群系 12   ← 关键，让群系边界天然成为切分线
        ///  4. 过小的碎片合回相邻最大块
        ///  5. 若仍有块超过阈值，递归再切
        ///
        /// ═══ 性能 ═══
        ///  用数组/字典索引代替 List.Contains，整体 O(n log n)。
        /// ═══
        /// <summary>
        /// 把一个大块切成若干子块（v4 —— 按目标面积均匀切分，融合地理特征）。
        ///
        /// ═══ 为什么重写 ═══
        ///
        /// v3 按 biome_id 分组切分，但实测 `biome_id` 有 94.5% 的格子为空，
        /// 绝大多数格子归到同一个 "none" 簇 → 切不动。
        ///
        /// 用户目标：每块约 50000 格。
        ///
        /// ═══ 本版算法：K-means 风格的地理分区 ═══
        ///
        ///   1. 算出块内要切成几份（land / 目标面积）
        ///   2. 用「最远点采样」选出 K 个初始种子（保证分散）
        ///   3. 多源 Dijkstra 区域生长，代价考虑地形：
        ///        平地 1 / 丘陵 4 / 沙漠 6 / 高山 20
        ///      这样自然沿着山脉、沙漠这些「难走的地方」裂开
        ///   4. 各区域的质心作为新种子，迭代 2 轮（K-means 精化）
        ///   5. 过小的碎片并入相邻最大块
        ///
        /// 输出：面积较均匀、边界贴合地形的子块。
        /// ═══
        /// <summary>
        /// 把地理位置接近的小块合并成「大陆」。
        ///
        /// ═══ 为什么需要 ═══
        /// 第一遍按水域切分会得到几百个碎块（岛屿、半岛、海湾隔开的陆地）。
        /// 这些块单独看都很小，但它们在**地理上属于同一片大陆**，
        /// 应该作为整体再按自然边界切分，而不是先合并成巨块或全部丢弃。
        ///
        /// ═══ 算法 ═══
        /// 用并查集：若两个块的地理距离 ≤ mergeGap，就连通。
        /// mergeGap 按块面积自适应：sqrt(land/π) × 2，
        ///   即：块越大，允许合并的距离越远。
        ///
        /// 结果按面积降序返回。
        /// ═══
        /// </summary>
        private static List<Area> MergeIntoLands(List<Area> pBlocks, int pMinRegion)
        {
            if (pBlocks == null || pBlocks.Count == 0) return new List<Area>();
            if (pBlocks.Count == 1) return new List<Area>(pBlocks);

            int n = pBlocks.Count;
            var parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;

            int Find(int x)
            {
                while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
                return x;
            }
            void Union(int a, int b)
            {
                int ra = Find(a), rb = Find(b);
                if (ra != rb) parent[ra] = rb;
            }

            // 预计算包围盒
            var bounds = new int[n][];
            for (int i = 0; i < n; i++) bounds[i] = GetBounds(pBlocks[i]);

            // 两两判断（n=441 时是 9.7 万次，可接受）
            for (int i = 0; i < n; i++)
            {
                int[] bi = bounds[i];
                // 允许的合并距离：按较小块的尺度
                float scaleI = Mathf.Sqrt(Mathf.Max(1, pBlocks[i].land) / Mathf.PI);

                for (int j = i + 1; j < n; j++)
                {
                    int[] bj = bounds[j];

                    // 包围盒间隙
                    int gx = bi[0] > bj[2] ? bi[0] - bj[2] : (bj[0] > bi[2] ? bj[0] - bi[2] : 0);
                    int gy = bi[1] > bj[3] ? bi[1] - bj[3] : (bj[1] > bi[3] ? bj[1] - bi[3] : 0);
                    int gap = Mathf.Max(gx, gy);

                    float scaleJ = Mathf.Sqrt(Mathf.Max(1, pBlocks[j].land) / Mathf.PI);
                    // ★ 按**较小**块的尺度，且不超过 30 格。
                    //   离线测试证实：用 max×2 且上限 120 会把被 100 格宽海峡
                    //   隔开的两块大陆错误合并成一块。
                    float allow = Mathf.Min(scaleI, scaleJ) * 1.5f;
                    allow = Mathf.Max(allow, 6f);
                    allow = Mathf.Min(allow, 30f);

                    if (gap <= allow) Union(i, j);
                }
            }

            // 按根分组
            var groups = new Dictionary<int, Area>();
            for (int i = 0; i < n; i++)
            {
                int r = Find(i);
                if (!groups.TryGetValue(r, out Area merged))
                {
                    merged = new Area { id = pBlocks[i].id };
                    groups[r] = merged;
                }
                merged.tiles.AddRange(pBlocks[i].tiles);
                merged.land += pBlocks[i].land;
            }

            var result = new List<Area>(groups.Values);
            result.Sort((x, y) => y.land.CompareTo(x.land));
            return result;
        }

        /// <summary>
        /// 把一个大块按自然地理边界切分成若干子块。
        ///
        /// ═══ v6 设计（参考现实地理）═══
        ///
        /// 旧版问题：
        ///   · 种子用包围盒网格 → 可能落在同一条河谷两岸
        ///   · 代价只考虑丘陵/沙漠 → 山脉和植被边界没有体现
        ///   · 块数 k 按固定面积算 → 大地图切得不够细
        ///
        /// 新版：
        ///   1. 种子 = 「边界强度最低」的位置（地理核心）
        ///      边界强度 = 8 邻域的地形变化代价之和
        ///      → 种子落在草原腹地、森林中心，而不是山脊上
        ///   2. 多源 Dijkstra，代价涵盖：
        ///      植被转移（含温带/热带区分）+ 丘陵 + 高山 + 窄陆地
        ///   3. 区域生长后按目标面积重新平衡
        ///
        /// ═══ 性能 ═══
        ///   · 边界强度缓存（每格只算一次）
        ///   · 单次 Dijkstra，不做迭代精化
        ///   · HARD_LIMIT 保护
        /// ═══
        private static List<Area> SplitByNaturalBorders(Area pBlock, ref int pNextId, int pMinRegion, int pTargetK)
        {
            var result = new List<Area>();
            if (pBlock == null || pBlock.tiles == null || pBlock.tiles.Count == 0)
            {
                if (pBlock != null) result.Add(pBlock);
                return result;
            }

            int k = Mathf.Max(2, pTargetK);
            k = Mathf.Min(k, Mathf.Max(2, pBlock.tiles.Count / 256));
            if (k <= 1) { result.Add(pBlock); return result; }

            int n = pBlock.tiles.Count;

            // ── 1. 预计算每格的地形类别与边界强度 ──
            var kinds = new TerrainCost.Kind[n];
            var strength = new float[n];

            // 用 tile_id 做索引（游戏保证唯一）
            int maxId = 0;
            var idOf = new Dictionary<WorldTile, int>(n);
            for (int i = 0; i < n; i++)
            {
                WorldTile t = pBlock.tiles[i];
                if (t == null || t.data == null) { kinds[i] = TerrainCost.Kind.None; continue; }
                idOf[t] = i;
                int id = t.data.tile_id;
                if (id > maxId) maxId = id;
            }

            for (int i = 0; i < n; i++)
            {
                WorldTile t = pBlock.tiles[i];
                if (t == null) continue;
                kinds[i] = TerrainCost.Classify(t);
            }

            // 边界强度 = 8 邻域的地形转移代价之和
            for (int i = 0; i < n; i++)
            {
                WorldTile t = pBlock.tiles[i];
                if (t == null) continue;

                float s = 0f;
                WorldTile[] ns = t.neighboursAll;
                if (ns != null)
                {
                    for (int j = 0; j < ns.Length; j++)
                    {
                        WorldTile nb = ns[j];
                        if (nb == null) { s += 9999f; continue; }   // 地图边缘
                        if (nb.is_liquid) { s += 9999f; continue; } // 海岸线
                        // 只统计块内的地形变化（和块外比较无意义）
                        if (!idOf.ContainsKey(nb)) continue;
                        s += TerrainCost.StepCost(t, nb, kinds[i]);
                    }
                }
                strength[i] = s;
            }

            // ── 2. 选种子：边界强度最低，且彼此间隔足够 ──
            List<int> seedIdx = PickCoreSeeds(pBlock, strength, k);
            if (seedIdx.Count < 2) { result.Add(pBlock); return result; }
            k = seedIdx.Count;

            var seeds = new List<WorldTile>(k);
            foreach (int i in seedIdx) seeds.Add(pBlock.tiles[i]);

            // ── 3. 多源 Dijkstra（自然边界代价）──
            var inBlock = new HashSet<WorldTile>(pBlock.tiles);
            var owner = new Dictionary<WorldTile, int>(n);
            AssignWithNaturalCost(pBlock, inBlock, seeds, owner);

            // ── 4. 按归属分组 ──
            var buckets = new Dictionary<int, Area>();
            for (int i = 0; i < n; i++)
            {
                WorldTile t = pBlock.tiles[i];
                if (t == null) continue;

                int o;
                if (!owner.TryGetValue(t, out o)) o = 0;

                if (!buckets.TryGetValue(o, out Area a))
                {
                    a = new Area { id = pNextId++ };
                    buckets[o] = a;
                }
                a.tiles.Add(t);
                a.land++;
            }

            // 校验覆盖
            int covered = 0;
            foreach (Area a in buckets.Values) covered += a.land;
            if (covered != pBlock.land)
            {
                result.Add(pBlock);
                return result;
            }

            var pieces = new List<Area>(buckets.Values);
            pieces.Sort((x, y) => y.land.CompareTo(x.land));

            // ── 5. 过小的并入相邻最大块（按包围盒距离，O(1)）──
            int minPiece = Mathf.Max(64, Mathf.Min(pMinRegion, pBlock.land / (k * 4)));
            var big = new List<Area>();
            var tiny = new List<Area>();
            foreach (Area a in pieces)
            {
                if (a.land < minPiece) tiny.Add(a);
                else big.Add(a);
            }
            if (big.Count == 0) { big.AddRange(pieces); tiny.Clear(); }

            var bigBounds = new List<float[]>(big.Count);
            foreach (Area b in big)
            {
                int[] bb = GetBounds(b);
                bigBounds.Add(new float[]
                {
                    (bb[0] + bb[2]) * 0.5f,
                    (bb[1] + bb[3]) * 0.5f
                });
            }

            foreach (Area t in tiny)
            {
                int[] tb = GetBounds(t);
                float tcx = (tb[0] + tb[2]) * 0.5f;
                float tcy = (tb[1] + tb[3]) * 0.5f;

                int bestI = -1;
                float bestD = float.MaxValue;
                for (int bi = 0; bi < bigBounds.Count; bi++)
                {
                    float dx = tcx - bigBounds[bi][0];
                    float dy = tcy - bigBounds[bi][1];
                    float d = dx * dx + dy * dy;
                    if (d < bestD) { bestD = d; bestI = bi; }
                }

                if (bestI < 0) { big.Add(t); continue; }
                big[bestI].tiles.AddRange(t.tiles);
                big[bestI].land += t.land;
            }

            return big.Count > 0 ? big : pieces;
        }

        /// <summary>
        /// 选种子：边界强度最低的位置，且彼此间隔 ≥ minGap。
        ///
        /// <summary>
        /// 选种子：候选池内的最远点采样。
        ///
        /// ═══ 离线测试验证的关键改进 ═══
        ///
        /// 旧实现「按边界强度排序后逐个取，间隔 ≥ gap」的问题：
        ///   纯平地上边界强度全相等 → 排序退化 → 种子全挤在一起
        ///   → 少数区域吞掉大片，其余全是碎块
        ///   （实测：最大块占 24%，还有 361 格的小碎块）
        ///
        /// 新实现「候选池 + 最远点采样」：
        ///   1. 取边界强度最低的 1/8 作为候选池（这些是地理核心）
        ///   2. 在候选池里做最远点采样（保证几何均匀）
        ///   → 实测：最大块降到 10.1%，面积分布集中在目标值附近
        ///
        /// 同时兼顾了「种子落在核心区」和「种子分布均匀」两个目标。
        /// ═══
        /// </summary>
        private static List<int> PickCoreSeeds(Area pBlock, float[] pStrength, int pK)
        {
            int n = pBlock.tiles.Count;
            var seeds = new List<int>(pK);
            if (n == 0) return seeds;

            // ── 候选池：按边界强度升序取前 1/8（至少 k×20）──
            var order = new List<int>(n);
            for (int i = 0; i < n; i++) order.Add(i);
            order.Sort((a, b) => pStrength[a].CompareTo(pStrength[b]));

            int poolSize = Mathf.Min(n, Mathf.Max(pK * 20, n / 8));
            var pool = new List<int>(poolSize);
            for (int i = 0; i < poolSize; i++) pool.Add(order[i]);

            // ── 最远点采样 ──
            seeds.Add(pool[0]);   // 强度最低的作为第一个种子

            while (seeds.Count < pK)
            {
                int bestIdx = -1;
                float bestMinDist = -1f;

                for (int pi = 0; pi < pool.Count; pi++)
                {
                    int cand = pool[pi];
                    WorldTile ct = pBlock.tiles[cand];
                    if (ct == null) continue;

                    float minD = float.MaxValue;
                    bool already = false;

                    for (int si = 0; si < seeds.Count; si++)
                    {
                        WorldTile st = pBlock.tiles[seeds[si]];
                        if (st == null) continue;
                        float dx = ct.x - st.x, dy = ct.y - st.y;
                        float d = dx * dx + dy * dy;
                        if (d < 1f) { already = true; break; }
                        if (d < minD) minD = d;
                    }

                    if (already) continue;
                    if (minD > bestMinDist) { bestMinDist = minD; bestIdx = cand; }
                }

                if (bestIdx < 0) break;
                seeds.Add(bestIdx);
            }

            return seeds;
        }


        /// <summary>
        /// 多源 Dijkstra，代价 = 植被转移 + 地形起伏 + 窄陆地。
        /// </summary>
        private static void AssignWithNaturalCost(Area pBlock, HashSet<WorldTile> pInBlock,
                                                   List<WorldTile> pSeeds, Dictionary<WorldTile, int> pOwner)
        {
            pOwner.Clear();

            var pq = new PriorityQueue();
            var cost = new Dictionary<WorldTile, float>(pBlock.tiles.Count);

            for (int i = 0; i < pSeeds.Count; i++)
            {
                WorldTile s = pSeeds[i];
                if (s == null) continue;
                cost[s] = 0f;
                pOwner[s] = i;
                pq.Push(s, 0f);
            }

            while (pq.Count > 0)
            {
                WorldTile cur;
                float c;
                pq.Pop(out cur, out c);

                if (cost.TryGetValue(cur, out float known) && c > known) continue;

                int curOwner = pOwner[cur];
                TerrainCost.Kind curKind = TerrainCost.Classify(cur);

                WorldTile[] ns = cur.neighboursAll;
                if (ns == null) continue;

                foreach (WorldTile nb in ns)
                {
                    if (nb == null) continue;
                    if (!pInBlock.Contains(nb)) continue;

                    float step = TerrainCost.StepCost(cur, nb, curKind);
                    if (step >= 9999f) continue;   // 水域不可穿越

                    float nc = c + step;
                    if (cost.TryGetValue(nb, out float old) && nc >= old) continue;

                    cost[nb] = nc;
                    pOwner[nb] = curOwner;
                    pq.Push(nb, nc);
                }
            }
        }


        /// <summary>
        /// 按包围盒网格取种子：把块的包围盒划成 k 个格子，每格取一个最靠近中心的实际格子。
        ///
        /// 复杂度 O(n + k)，远优于最远点采样的 O(n×k)（后者在百万格块上要跑千万次距离计算）。
        /// </summary>
        private static List<WorldTile> PickGridSeeds(Area pBlock, int pK)
        {
            var seeds = new List<WorldTile>(pK);

            int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
            foreach (WorldTile t in pBlock.tiles)
            {
                if (t.x < minX) minX = t.x;
                if (t.x > maxX) maxX = t.x;
                if (t.y < minY) minY = t.y;
                if (t.y > maxY) maxY = t.y;
            }

            float bw = Mathf.Max(1, maxX - minX);
            float bh = Mathf.Max(1, maxY - minY);

            // 选一个接近正方形的网格划分
            int cols = Mathf.CeilToInt(Mathf.Sqrt(pK * bw / Mathf.Max(1f, bh)));
            cols = Mathf.Clamp(cols, 1, pK);
            int rows = Mathf.CeilToInt((float)pK / cols);

            // 每个网格单元找一个代表
            var cellBest = new WorldTile[cols * rows];
            var cellBestD = new float[cols * rows];
            for (int i = 0; i < cellBestD.Length; i++) cellBestD[i] = float.MaxValue;

            foreach (WorldTile t in pBlock.tiles)
            {
                int cx = Mathf.Clamp((int)((t.x - minX) / bw * cols), 0, cols - 1);
                int cy = Mathf.Clamp((int)((t.y - minY) / bh * rows), 0, rows - 1);
                int idx = cy * cols + cx;

                // 离单元中心最近
                float centerX = minX + (cx + 0.5f) * bw / cols;
                float centerY = minY + (cy + 0.5f) * bh / rows;
                float dx = t.x - centerX, dy = t.y - centerY;
                float d = dx * dx + dy * dy;

                if (d < cellBestD[idx]) { cellBestD[idx] = d; cellBest[idx] = t; }
            }

            for (int i = 0; i < cellBest.Length; i++)
            {
                if (cellBest[i] != null) seeds.Add(cellBest[i]);
            }

            return seeds;
        }

        /// <summary>最远点采样（保留，当前不使用）。</summary>
        private static List<WorldTile> PickFarthestSeeds(Area pBlock, int pK)
        {
            var seeds = new List<WorldTile>(pK);
            var tiles = pBlock.tiles;

            // 第一个：包围盒中心最近的格子
            int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
            foreach (WorldTile t in tiles)
            {
                if (t.x < minX) minX = t.x;
                if (t.x > maxX) maxX = t.x;
                if (t.y < minY) minY = t.y;
                if (t.y > maxY) maxY = t.y;
            }
            float cx = (minX + maxX) * 0.5f, cy = (minY + maxY) * 0.5f;

            WorldTile first = null;
            float bestD = float.MaxValue;
            foreach (WorldTile t in tiles)
            {
                float dx = t.x - cx, dy = t.y - cy;
                float d = dx * dx + dy * dy;
                if (d < bestD) { bestD = d; first = t; }
            }
            if (first == null) return seeds;
            seeds.Add(first);

            // 后续：每次选「到已有种子集最近距离最大」的格子
            var minDist = new float[tiles.Count];
            for (int i = 0; i < minDist.Length; i++) minDist[i] = float.MaxValue;

            while (seeds.Count < pK)
            {
                WorldTile last = seeds[seeds.Count - 1];
                int bestIdx = -1;
                float farthest = -1f;

                for (int i = 0; i < tiles.Count; i++)
                {
                    WorldTile t = tiles[i];
                    float dx = t.x - last.x, dy = t.y - last.y;
                    float d = dx * dx + dy * dy;
                    if (d < minDist[i]) minDist[i] = d;

                    if (minDist[i] > farthest)
                    {
                        farthest = minDist[i];
                        bestIdx = i;
                    }
                }

                if (bestIdx < 0 || farthest <= 1f) break;   // 已足够密集
                seeds.Add(tiles[bestIdx]);
            }

            return seeds;
        }

        /// <summary>多源 Dijkstra：把块内每格分给代价最小的种子。</summary>
        private static void AssignByDijkstra(Area pBlock, HashSet<WorldTile> pInBlock,
                                             List<WorldTile> pSeeds, Dictionary<WorldTile, int> pOwner)
        {
            pOwner.Clear();

            var pq = new PriorityQueue();
            var cost = new Dictionary<WorldTile, float>(pBlock.tiles.Count);

            for (int i = 0; i < pSeeds.Count; i++)
            {
                WorldTile s = pSeeds[i];
                if (s == null) continue;
                cost[s] = 0f;
                pOwner[s] = i;
                pq.Push(s, 0f);
            }

            while (pq.Count > 0)
            {
                WorldTile cur;
                float c;
                pq.Pop(out cur, out c);

                if (cost.TryGetValue(cur, out float known) && c > known) continue;

                int curOwner = pOwner[cur];

                WorldTile[] ns = cur.neighboursAll;
                if (ns == null) continue;

                foreach (WorldTile nb in ns)
                {
                    if (nb == null) continue;
                    if (!pInBlock.Contains(nb)) continue;
                    if (!IsPassableLand(nb)) continue;

                    // 地形代价：越难走的地方越可能成为边界
                    float step = 1f;
                    try
                    {
                        TileRank rank = nb.main_type.rank_type;
                        if (rank == TileRank.Low) step = 4f;
                        else if (rank == TileRank.High) step = 20f;
                    }
                    catch { }

                    if (step == 1f && IsDesert(nb)) step = 6f;

                    float nc = c + step;
                    if (cost.TryGetValue(nb, out float old) && nc >= old) continue;

                    cost[nb] = nc;
                    pOwner[nb] = curOwner;
                    pq.Push(nb, nc);
                }
            }
        }


        /// <summary>取格子的群系标识（用于分组）。</summary>
        private static string getBiomeKey(WorldTile pTile)
        {
            if (pTile == null) return "none";
            try
            {
                string id = pTile.main_type.biome_id;
                if (!string.IsNullOrEmpty(id)) return id;

                // 退回 biome_tags
                HashSet<BiomeTag> tags = pTile.main_type.biome_tags;
                if (tags != null && tags.Count > 0)
                {
                    foreach (BiomeTag t in tags) return t.ToString();
                }
            }
            catch { }
            return "none";
        }

        /// <summary>简单的二叉堆优先队列（避免引入额外依赖）。</summary>
        private sealed class PriorityQueue
        {
            private readonly List<WorldTile> _items = new List<WorldTile>();
            private readonly List<float> _keys = new List<float>();

            public int Count { get { return _items.Count; } }

            public void Push(WorldTile pItem, float pKey)
            {
                _items.Add(pItem);
                _keys.Add(pKey);
                int i = _items.Count - 1;
                while (i > 0)
                {
                    int parent = (i - 1) / 2;
                    if (_keys[parent] <= _keys[i]) break;
                    Swap(i, parent);
                    i = parent;
                }
            }

            public void Pop(out WorldTile pItem, out float pKey)
            {
                pItem = _items[0];
                pKey = _keys[0];

                int last = _items.Count - 1;
                _items[0] = _items[last];
                _keys[0] = _keys[last];
                _items.RemoveAt(last);
                _keys.RemoveAt(last);

                if (_items.Count == 0) return;

                int i = 0;
                while (true)
                {
                    int l = i * 2 + 1, r = l + 1, sm = i;
                    if (l < _items.Count && _keys[l] < _keys[sm]) sm = l;
                    if (r < _items.Count && _keys[r] < _keys[sm]) sm = r;
                    if (sm == i) break;
                    Swap(i, sm);
                    i = sm;
                }
            }

            private void Swap(int a, int b)
            {
                WorldTile ti = _items[a]; _items[a] = _items[b]; _items[b] = ti;
                float tk = _keys[a]; _keys[a] = _keys[b]; _keys[b] = tk;
            }
        }


        /// <summary>在块内挑选彼此分散的种子点。</summary>
        private static List<WorldTile> PickSpreadSeeds(Area pBlock, int pCount)
        {
            var seeds = new List<WorldTile>();
            if (pBlock.tiles.Count == 0) return seeds;

            // 计算包围盒
            int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
            foreach (WorldTile t in pBlock.tiles)
            {
                if (t.x < minX) minX = t.x;
                if (t.x > maxX) maxX = t.x;
                if (t.y < minY) minY = t.y;
                if (t.y > maxY) maxY = t.y;
            }
            float cx = (minX + maxX) * 0.5f;
            float cy = (minY + maxY) * 0.5f;

            // 按象限选 4 个最靠近象限中心的格子
            var best = new WorldTile[4];
            var bestD = new float[4];
            for (int i = 0; i < 4; i++) bestD[i] = float.MaxValue;

            foreach (WorldTile t in pBlock.tiles)
            {
                int q = (t.x >= cx ? 1 : 0) + (t.y >= cy ? 2 : 0);
                if (q < 0 || q > 3) continue;
                float dx = t.x - cx;
                float dy = t.y - cy;
                float d = dx * dx + dy * dy;
                if (d < bestD[q]) { bestD[q] = d; best[q] = t; }
            }

            for (int i = 0; i < 4 && seeds.Count < pCount; i++)
            {
                if (best[i] != null) seeds.Add(best[i]);
            }
            // 不够就补块内第一个
            if (seeds.Count == 0 && pBlock.tiles.Count > 0) seeds.Add(pBlock.tiles[0]);

            return seeds;
        }

        /// <summary>计算质心、地形、是否孤岛、是否合格。</summary>
        private static void ComputeProperties(Area pArea, int pWorldLand)
        {
            pArea.qualifies = QualifiesByArea(pArea.land, pWorldLand);

            if (pArea.tiles.Count == 0) return;

            long sx = 0, sy = 0;
            // 地形统计
            int cDesert = 0, cGrass = 0, cForest = 0, cIce = 0, cSwamp = 0, cMountain = 0, cMystic = 0;

            foreach (WorldTile t in pArea.tiles)
            {
                sx += t.x;
                sy += t.y;

                switch (ClassifyTerrain(t))
                {
                    case TerrainKind.Desert: cDesert++; break;
                    case TerrainKind.Grass: cGrass++; break;
                    case TerrainKind.Forest: cForest++; break;
                    case TerrainKind.Ice: cIce++; break;
                    case TerrainKind.Swamp: cSwamp++; break;
                    case TerrainKind.Mountain: cMountain++; break;
                    case TerrainKind.Mystic: cMystic++; break;
                }

                if (IsHill(t)) cMountain++;
            }

            pArea.centroidX = (int)(sx / pArea.tiles.Count);
            pArea.centroidY = (int)(sy / pArea.tiles.Count);

            // 主地形
            int max = Math.Max(Math.Max(cDesert, cGrass), Math.Max(cForest, cMystic));
            max = Math.Max(max, Math.Max(cIce, cSwamp));
            if (max == 0) pArea.terrain = TerrainKind.Mixed;
            else if (max == cDesert) pArea.terrain = TerrainKind.Desert;
            else if (max == cGrass) pArea.terrain = TerrainKind.Grass;
            else if (max == cForest) pArea.terrain = TerrainKind.Forest;
            else if (max == cIce) pArea.terrain = TerrainKind.Ice;
            else if (max == cSwamp) pArea.terrain = TerrainKind.Swamp;
            else pArea.terrain = TerrainKind.Mystic;

            // 是否孤岛：抽查边缘格子，看四周是否都是水
            pArea.isIsland = CheckIsland(pArea);
        }

        private static bool CheckIsland(Area pArea)
        {
            try
            {
                int landEdge = 0, waterEdge = 0;
                int step = Math.Max(1, pArea.tiles.Count / 60);

                for (int i = 0; i < pArea.tiles.Count; i += step)
                {
                    WorldTile t = pArea.tiles[i];
                    WorldTile[] ns = t.neighboursAll;
                    if (ns == null) continue;
                    for (int k = 0; k < ns.Length; k++)
                    {
                        WorldTile nb = ns[k];
                        if (nb == null) { waterEdge++; continue; }
                        if (IsWater(nb)) waterEdge++;
                        else landEdge++;
                    }
                }
                // 边缘全是水 → 孤岛
                return waterEdge > 0 && landEdge == 0;
            }
            catch
            {
                return false;
            }
        }

        // ═══════════ 命名 ═══════════

        // ═══════════ 命名（v3）═══════════

        /// <summary>
        /// 现实地理词根池 —— 参照东亚/世界地名构词法。
        ///
        /// 分为「方位」「地形」「雅称」三类，组合时尽量不重复。
        /// </summary>
        private static readonly string[] DirectionRoots =
        {
            "东", "西", "南", "北", "中", "朔", "朔方", "越", "陇", "燕",
            "秦", "晋", "楚", "蜀", "吴", "齐", "赵", "魏", "韩", "梁",
            "幽", "冀", "并", "凉", "益", "荆", "扬", "交", "豫", "雍"
        };

        private static readonly string[] TerrainRoots =
        {
            "原", "野", "川", "泽", "陵", "丘", "谷", "洲", "浦", "甸",
            "皋", "隰", "坡", "岭", "坰", "隩", "屿", "沚", "垠", "壤"
        };

        private static readonly string[] ElegantRoots =
        {
            "朔漠", "河朔", "江南", "塞北", "岭南", "中原", "关东", "关西",
            "两川", "三秦", "九原", "五岭", "朔方", "陇右", "河东", "河西",
            "淮左", "淮右", "江左", "江右", "山南", "山北", "海东", "海西",
            "北庭", "西庭", "南庭", "东庭", "朔庭", "汉中", "巴蜀", "荆襄"
        };

        private static readonly string[] SuffixRoots =
        {
            "", "之地", "之境", "诸州", "列城", "群邑", "万里", "八荒",
            "四野", "百川", "千嶂", "故土"
        };

        private static readonly string[] IslandRoots =
        {
            "浮岛", "孤屿", "沧溟", "玄洲", "蓬岛", "瀛洲", "方丈", "员峤",
            "岛夷", "海隅", "绝岛", "遗洲"
        };

        /// <summary>确定性哈希，同一世界同一年结果稳定。</summary>
        private static int StableHash(string pText, int pSeed)
        {
            unchecked
            {
                uint h = (uint)pSeed * 0x9E3779B9u;
                if (pText != null)
                {
                    for (int i = 0; i < pText.Length; i++)
                        h = (h ^ pText[i]) * 0x85EBCA6Bu;
                }
                h ^= h >> 16; h *= 0x7FEB352Du;
                h ^= h >> 15; h *= 0x846CA68Bu;
                h ^= h >> 16;
                return (int)(h & 0x7FFFFFFF);
            }
        }

        /// <summary>
        /// 用大区内城市名给大区命名（用户要求）。
        /// 优先取城市数最多、或最先出现的城市名做主名。
        /// </summary>
        public static void NameByCities(List<Area> pAreas)
        {
            if (pAreas == null || pAreas.Count == 0) return;

            var used = new HashSet<string>();

            // 先登记「沿用下来的名字」，避免后面起名时撞车
            foreach (Area a in pAreas)
            {
                if (a == null || a.isFragment) continue;
                if (a.nameLocked && !string.IsNullOrEmpty(a.name)) used.Add(a.name);
            }

            foreach (Area a in pAreas)
            {
                if (a.isFragment) continue;

                // 地盘没变的，保留旧名
                if (a.nameLocked && !string.IsNullOrEmpty(a.name)) continue;

                string name = null;

                // 1) 有城市 → 用城市名派生
                if (a.cityNames != null && a.cityNames.Count > 0)
                {
                    name = DeriveFromCity(a.cityNames[0], a);
                }

                // 2) 无城市 → 用方位+地形组合
                if (string.IsNullOrEmpty(name))
                {
                    name = ComposeName(a, 0);
                }

                // 3) 去重：换词根而不是加数字
                if (used.Contains(name))
                {
                    for (int attempt = 1; attempt <= 40; attempt++)
                    {
                        string alt = ComposeName(a, attempt);
                        if (!used.Contains(alt)) { name = alt; break; }
                    }
                }
                // 极端情况才加序号
                if (used.Contains(name))
                {
                    int n = 2;
                    string baseName = name;
                    while (used.Contains(baseName + Romanize(n))) n++;
                    name = baseName + Romanize(n);
                }

                a.name = name;
                used.Add(name);
            }
        }

        /// <summary>从城市名派生大区名，如「长安」→「长安原」，「洛阳」→「洛阳川」。</summary>
        private static string DeriveFromCity(string pCityName, Area pArea)
        {
            if (string.IsNullOrEmpty(pCityName)) return null;

            // 去掉常见行政后缀
            string core = pCityName;
            string[] stripSuffix = { "市", "城", "镇", "村", "邑", "郡", "州", "府", "县" };
            foreach (string s in stripSuffix)
            {
                if (core.Length > 2 && core.EndsWith(s))
                {
                    core = core.Substring(0, core.Length - s.Length);
                    break;
                }
            }
            if (string.IsNullOrEmpty(core)) return null;
            if (core.Length > 8) core = core.Substring(0, 8);

            if (pArea != null && pArea.isIsland)
                return core + IslandRoots[StableHash(core, 7) % IslandRoots.Length];

            // 城市名 + 地理后缀
            string[] citySuffix = { "之地", "原", "野", "川", "境", "诸州", "列城", "之地" };
            // 让结果稳定：按城市名哈希选后缀
            string suf = citySuffix[StableHash(core, 13) % citySuffix.Length];

            return core + suf;
        }

        /// <summary>用词根组合出一个大区名。</summary>
        private static string ComposeName(Area pArea, int pAttempt)
        {
            int seed = (pArea != null ? pArea.id * 7919 : 0) + pAttempt * 104729;

            // 孤岛
            if (pArea != null && pArea.isIsland)
            {
                int idx = StableHash(null, seed) % IslandRoots.Length;
                return IslandRoots[idx];
            }

            int mode = StableHash(null, seed) % 5;

            switch (mode)
            {
                case 0: // 雅称（如「河朔」「江南」）
                    return ElegantRoots[StableHash(null, seed + 1) % ElegantRoots.Length];

                case 1: // 方位 + 地形（如「东原」「北泽」）
                    return DirectionRoots[StableHash(null, seed + 2) % DirectionRoots.Length]
                         + TerrainRoots[StableHash(null, seed + 3) % TerrainRoots.Length];

                case 2: // 古地名 + 地形（如「秦川」「陇原」）
                    return DirectionRoots[StableHash(null, seed + 4) % DirectionRoots.Length]
                         + TerrainRoots[StableHash(null, seed + 5) % TerrainRoots.Length];

                case 3: // 地名 + 后缀（如「朔方之地」）
                    return ElegantRoots[StableHash(null, seed + 6) % ElegantRoots.Length]
                         + SuffixRoots[StableHash(null, seed + 7) % SuffixRoots.Length];

                default: // 方位 + 雅称
                    return DirectionRoots[StableHash(null, seed + 8) % DirectionRoots.Length]
                         + ElegantRoots[StableHash(null, seed + 9) % ElegantRoots.Length];
            }
        }

        /// <summary>把数字转成中文序号（仅在极端重复时用）。</summary>
        private static string Romanize(int pN)
        {
            string[] digits = { "零", "一", "二", "三", "四", "五", "六", "七", "八", "九" };
            if (pN <= 10) return pN == 10 ? "十" : digits[pN];
            if (pN < 20) return "十" + digits[pN - 10];
            if (pN < 100) return digits[pN / 10] + "十" + (pN % 10 > 0 ? digits[pN % 10] : "");
            return pN.ToString();
        }

        /// <summary>
        /// 标记一块地是否「足以建城」。
        ///
        /// 判断依据（按优先级）：
        ///   1. 区内是否有 zone 的 _good_for_new_city = true（游戏原生判定）
        ///   2. 兜底：面积 ≥ MIN_CITY_LAND 格
        ///
        /// 用户要求：太小的陆地（无法建立城市）不划成大区。
        /// </summary>
        private static void MarkBuildable(List<Area> pAreas)
        {
            if (pAreas == null) return;

            // 游戏要求：所在岛（连通陆块）≥ 300 格才能建城
            const int MIN_ISLAND_TILES = 300;

            foreach (Area pArea in pAreas)
            {
                int buildableTiles = 0;

                if (pArea.tiles != null)
                {
                    for (int i = 0; i < pArea.tiles.Count; i++)
                    {
                        if (IsBuildableLand(pArea.tiles[i])) buildableTiles++;
                    }
                }

                pArea.buildableLand = buildableTiles;

                // 判定：区内可建城地块数量是否足以支撑建城
                //   · 至少 ≥300 格（满足岛的尺寸要求）
                //   · 且占自身面积 ≥5%（避免大片荒漠包裹几个绿洲也算可建城）
                pArea.buildable = buildableTiles >= MIN_ISLAND_TILES &&
                                  buildableTiles * 20 >= pArea.land;
            }

            int ok = 0;
            int bad = 0;
            foreach (Area pArea in pAreas)
            {
                if (pArea.isFragment) continue;
                if (pArea.buildable) ok++; else bad++;
            }
            ExtLog.Info($"GeoRegion: 可建城大区 {ok} 个，无城市承载能力 {bad} 个");
        }

        /// <summary>能否建城的最低面积兜底阈值。</summary>
        public const int MIN_CITY_LAND = 20;

        /// <summary>旧接口保留：按方位+地形命名（不再使用，NameByCities 取代）。</summary>
        private static void AssignNames(List<Area> pAreas)
        {
            if (pAreas == null || pAreas.Count == 0) return;

            // 计算全图包围盒（用所有合格大区的质心）
            int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
            foreach (Area a in pAreas)
            {
                if (a.centroidX < minX) minX = a.centroidX;
                if (a.centroidX > maxX) maxX = a.centroidX;
                if (a.centroidY < minY) minY = a.centroidY;
                if (a.centroidY > maxY) maxY = a.centroidY;
            }
            float cx = (minX + maxX) * 0.5f;
            float cy = (minY + maxY) * 0.5f;
            float w = Math.Max(1f, maxX - minX);
            float h = Math.Max(1f, maxY - minY);

            var used = new HashSet<string>();

            for (int i = 0; i < pAreas.Count; i++)
            {
                Area a = pAreas[i];
                string dir = DirectionName(a.centroidX, a.centroidY, cx, cy, w, h);
                string terrainPart = TerrainWord(a.terrain, a.isIsland);

                string baseName = dir + terrainPart;
                if (!used.Contains(baseName))
                {
                    a.name = baseName;
                    used.Add(baseName);
                }
                else
                {
                    a.name = baseName + (i + 1);
                    used.Add(a.name);
                }
            }
        }

        private static string DirectionName(int pX, int pY, float pCx, float pCy, float pW, float pH)
        {
            float rx = (pX - pCx) / pW;   // -0.5 .. 0.5
            float ry = (pY - pCy) / pH;

            string ns = ry < -0.16f ? "北" : ry > 0.16f ? "南" : "";
            string ew = rx < -0.16f ? "西" : rx > 0.16f ? "东" : "";

            if (ns.Length == 0 && ew.Length == 0) return "中央";
            return ew + ns;
        }

        private static string TerrainWord(TerrainKind pKind, bool pIsIsland)
        {
            if (pIsIsland) return "岛";

            switch (pKind)
            {
                case TerrainKind.Desert: return "漠";
                case TerrainKind.Ice: return "原";
                case TerrainKind.Swamp: return "泽";
                case TerrainKind.Forest: return "林";
                case TerrainKind.Mountain: return "山";
                case TerrainKind.Mystic: return "境";
                case TerrainKind.Grass: return "野";
                default: return "陆";
            }
        }

        // ═══════════ 查询接口（供称帝判定使用）═══════════

        /// <summary>
        /// 找到指定格子所属的大区。
        /// 若该格在并入的碎片上，返回的是碎片本身（其 owner 指向宿主大区），
        /// <summary>
        /// 快速判定某个格子是否属于指定大区。
        ///
        /// ═══ 为什么需要 ═══
        /// `FindAreaOf` 是 O(所有大区的格子总数) 的线性搜索，
        /// 在百万格地图上调用一次就要遍历上百万项。
        /// 相邻性检查需要在循环里反复调用，必须 O(1)。
        ///
        /// 做法：用 `tile_id` 建一个哈希集合，首次调用时缓存。
        /// ═══
        /// </summary>
        public static bool FindAreaOfRaw(Area pArea, WorldTile pTile)
        {
            if (pArea == null || pTile == null) return false;
            if (pArea.tiles == null || pArea.tiles.Count == 0) return false;
            if (pTile.data == null) return false;

            try
            {
                // 缓存该大区的 tile_id 集合
                if (pArea._tileIdCache == null)
                {
                    var set = new HashSet<int>(pArea.tiles.Count);
                    for (int i = 0; i < pArea.tiles.Count; i++)
                    {
                        WorldTile t = pArea.tiles[i];
                        if (t == null || t.data == null) continue;
                        set.Add(t.data.tile_id);
                    }
                    pArea._tileIdCache = set;
                }

                return pArea._tileIdCache.Contains(pTile.data.tile_id);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 按需计算某个大区的智慧人口总数。
        ///
        /// ═══ 口径 ═══
        /// 统计落在该大区瓦片上的所有「智慧单位」人口。
        /// 与本体 `LineageLedger.WorldSapientPopulation()` 的口径保持一致，
        /// 只是把范围从全图缩小到大区。
        ///
        /// ═══ 性能 ═══
        /// 只遍历大区内的瓦片，不做全图扫描。
        /// 结果缓存在 Area.population，populationDirty 时重算。
        /// ═══
        /// </summary>
        public static int EnsurePopulation(Area pArea)
        {
            if (pArea == null) return 0;
            if (!pArea.populationDirty && pArea.population > 0) return pArea.population;

            int total = 0;
            var seenUnits = new HashSet<long>();

            try
            {
                List<WorldTile> tiles = AllTilesOf(pArea);
                if (tiles == null) { pArea.population = 0; pArea.populationDirty = false; return 0; }

                // 大区内已统计过的城市（避免重复累加）
                var seenCities = new HashSet<long>();

                for (int i = 0; i < tiles.Count; i++)
                {
                    WorldTile t = tiles[i];
                    if (t == null) continue;

                    // ── 单位人口 ──
                    if (t.hasUnits())
                    {
                        try
                        {
                            t.doUnits(delegate (Actor a)
                            {
                                if (a == null || a.data == null) return true;
                                if (!a.isAlive()) return true;

                                // 只统计智慧生物
                                bool sapient = true;
                                try { sapient = a.isSapient(); } catch { }
                                if (!sapient) return true;

                                if (seenUnits.Add(a.getID()))
                                {
                                    try { total += a.getHealth(); } catch { }
                                }
                                return true;
                            });
                        }
                        catch { }
                    }

                    // ── 城市人口 ──
                    City city = null;
                    try { city = t.zone_city; } catch { }
                    if (city != null)
                    {
                        bool alive = true;
                        try { alive = !city.isRekt() && city.isAlive(); } catch { }
                        if (alive && seenCities.Add(city.getID()))
                        {
                            try { total += city.getPopulationPeople(); } catch { }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug($"GeoRegion.EnsurePopulation 异常: {e.Message}");
            }

            pArea.population = total;
            pArea.populationDirty = false;
            return total;
        }

        /// <summary>
        /// 调用方需要用 isFragment / owner 判断归属。
        /// </summary>
        public static Area FindAreaOf(List<Area> pAreas, WorldTile pTile)
        {
            if (pAreas == null || pTile == null) return null;
            for (int i = 0; i < pAreas.Count; i++)
            {
                Area a = pAreas[i];
                if (a == null) continue;
                if (a.tiles == null) continue;
                for (int j = 0; j < a.tiles.Count; j++)
                {
                    if (a.tiles[j] == pTile) return a;
                }
            }
            return null;
        }

        /// <summary>
        /// 取得一个大区的全部瓦片（主体 + 已并入的碎片）。
        /// 称帝判定必须用这个口径，否则并入的碎片面积算进了分母却漏了分子。
        /// </summary>
        public static List<WorldTile> AllTilesOf(Area pArea)
        {
            var result = new List<WorldTile>();
            if (pArea == null) return result;

            if (pArea.tiles != null) result.AddRange(pArea.tiles);

            if (pArea.annexed != null)
            {
                foreach (Area f in pArea.annexed)
                {
                    if (f != null && f.tiles != null) result.AddRange(f.tiles);
                }
            }
            return result;
        }

        /// <summary>某王国在大区内的陆地格数（含并入碎片）。</summary>
        public static int RealmLandInArea(Kingdom pKingdom, Area pArea)
        {
            if (pKingdom == null || pArea == null) return 0;
            int count = 0;
            List<WorldTile> all = AllTilesOf(pArea);
            for (int i = 0; i < all.Count; i++)
            {
                WorldTile t = all[i];
                if (t == null) continue;
                try
                {
                    City city = t.zone != null ? t.zone.city : null;
                    if (city != null && city.kingdom == pKingdom) count++;
                }
                catch
                {
                }
            }
            return count;
        }

        /// <summary>某方在大区内的智慧人口（含并入碎片，排除船只）。</summary>
        /// <summary>
        /// 某国在大区内的人口（城市人口口径）。
        ///
        /// ═══ 为什么不用 Actor 数量 ═══
        ///
        /// 游戏里一座城 300 人口，地图上可能只有几十个 Actor 实体。
        /// 按 Actor 统计的话，称帝门槛的「人口占比」永远接近 0：
        ///   实测日志：areaPop 556，realmPop 1 → 0%（永远不可能达标）
        ///
        /// 所以分子分母都改用城市人口，保证比值有意义。
        /// ═══
        /// </summary>
        public static int RealmPopulationInArea(Kingdom pKingdom, Area pArea)
        {
            if (pKingdom == null || pArea == null) return 0;

            int count = 0;
            try
            {
                List<City> cities = pKingdom.cities;
                if (cities == null) return 0;

                for (int i = 0; i < cities.Count; i++)
                {
                    City c = cities[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt()) continue; } catch { }

                    WorldTile tile = null;
                    try { tile = c.getTile(); } catch { }
                    if (tile == null) continue;

                    if (!FindAreaOfRaw(pArea, tile)) continue;

                    try { count += c.getPopulationPeople(); } catch { }
                }
            }
            catch
            {
                return 0;
            }
            return count;
        }

        /// <summary>大区内全部智慧人口（含并入碎片）。</summary>
        /// <summary>
        /// 大区内总人口（城市人口口径）。
        ///
        /// 与 RealmPopulationInArea 同口径，否则比值没有意义。
        /// 见 RealmPopulationInArea 的说明。
        /// </summary>
        public static int AreaSapientPopulation(Area pArea)
        {
            if (pArea == null) return 0;

            int count = 0;
            try
            {
                if (World.world == null || World.world.cities == null) return 0;

                List<City> all = World.world.cities.list;
                if (all == null) return 0;

                for (int i = 0; i < all.Count; i++)
                {
                    City c = all[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt()) continue; } catch { }

                    WorldTile tile = null;
                    try { tile = c.getTile(); } catch { }
                    if (tile == null) continue;

                    if (!FindAreaOfRaw(pArea, tile)) continue;

                    try { count += c.getPopulationPeople(); } catch { }
                }
            }
            catch
            {
                return 0;
            }
            return count;
        }
    }
}
