using System;
using System.Collections.Generic;
using UnityEngine;

namespace ZongFaZhiExt.Core
{
    /// <summary>
    /// 地形分类与穿越代价表 —— 大区二次划分的核心。
    ///
    /// ═══ 设计思想 ═══
    ///
    /// 现实中的「洲」不是靠水域切的，而是沿着自然过渡带：
    ///   喜马拉雅 → 南亚/东亚
    ///   乌拉尔山 → 欧洲/亚洲
    ///   西奈沙漠+地峡 → 亚洲/非洲
    ///   巴拿马地峡 → 北美/南美
    ///
    /// 本类把这些自然特征量化为「穿越代价」，
    /// 在 Dijkstra 区域生长中，代价高的地方自然成为大区边界。
    ///
    /// ═══ 用户确认的参数 ═══
    ///   · 窄陆地阈值 3 格
    ///   · 区分温带/热带森林
    /// ═══
    /// </summary>
    public static class TerrainCost
    {
        // ═══════════ 参数 ═══════════

        /// <summary>窄陆地判定阈值（格）。东西或南北两侧都在此距离内有水 → 窄。</summary>
        public const int NARROW_THRESHOLD = 3;

        /// <summary>穿越基础代价。</summary>
        public const float COST_FLAT = 1f;
        /// <summary>丘陵。</summary>
        public const float COST_HILL = 4f;
        /// <summary>高山。</summary>
        public const float COST_MOUNTAIN = 20f;
        /// <summary>窄陆地（地峡、咽喉）。</summary>
        public const float COST_NARROW = 15f;

        // ═══════════ 地形分类 ═══════════

        /// <summary>植被/地形类型（比 BiomeTag 更贴近地理概念）。</summary>
        public enum Kind
        {
            None = 0,
            ForestTemperate,   // 温带森林（Birch, Maple）
            ForestTropical,    // 热带雨林（Jungle）
            Grass,             // 草原（Green, Savanna, Flower, Clover, Field, Soil）
            Desert,            // 沙漠（Desert, Wasteland, Sand）
            Ice,               // 冰原（Permafrost）
            Swamp,             // 沼泽（Swamp）
            Mountain,          // 石地/丘陵（Rocklands, Hills）
            Mystic,            // 特殊（Enchanted, Mushroom, Corrupted, Crystal, Infernal...）
        }

        /// <summary>把格子的 biome_tags 归入地理类别。</summary>
        public static Kind Classify(WorldTile pTile)
        {
            if (pTile == null) return Kind.None;
            try
            {
                HashSet<BiomeTag> tags = pTile.main_type.biome_tags;
                if (tags == null || tags.Count == 0) return Kind.None;

                // 冰原优先（极地覆盖其他特征）
                if (tags.Contains(BiomeTag.Permafrost)) return Kind.Ice;
                // 沙漠
                if (tags.Contains(BiomeTag.Desert) || tags.Contains(BiomeTag.Wasteland) ||
                    tags.Contains(BiomeTag.Sand)) return Kind.Desert;
                // 沼泽
                if (tags.Contains(BiomeTag.Swamp)) return Kind.Swamp;
                // 热带雨林
                if (tags.Contains(BiomeTag.Jungle)) return Kind.ForestTropical;
                // 温带森林
                if (tags.Contains(BiomeTag.Birch) || tags.Contains(BiomeTag.Maple)) return Kind.ForestTemperate;
                // 石地/丘陵
                if (tags.Contains(BiomeTag.Rocklands) || tags.Contains(BiomeTag.Hills)) return Kind.Mountain;
                // 草原
                if (tags.Contains(BiomeTag.Green) || tags.Contains(BiomeTag.Savanna) ||
                    tags.Contains(BiomeTag.Flower) || tags.Contains(BiomeTag.Clover) ||
                    tags.Contains(BiomeTag.Field) || tags.Contains(BiomeTag.Soil)) return Kind.Grass;
                // 特殊群系
                if (tags.Contains(BiomeTag.Enchanted) || tags.Contains(BiomeTag.Mushroom) ||
                    tags.Contains(BiomeTag.Corrupted) || tags.Contains(BiomeTag.Crystal) ||
                    tags.Contains(BiomeTag.Infernal) || tags.Contains(BiomeTag.Lemon) ||
                    tags.Contains(BiomeTag.Candy) || tags.Contains(BiomeTag.Garlic) ||
                    tags.Contains(BiomeTag.Solitude) || tags.Contains(BiomeTag.Paradox) ||
                    tags.Contains(BiomeTag.Singularity) || tags.Contains(BiomeTag.Celestial))
                    return Kind.Mystic;
            }
            catch { }
            return Kind.None;
        }

        // ═══════════ 植被转移代价矩阵 ═══════════

        /// <summary>
        /// 两种植被类别之间的穿越代价。
        ///
        /// 数值越大 → 越可能成为大区边界。
        ///
        /// 依据现实气候带：
        ///   · 温带森林 ↔ 热带雨林：气候带剧变，代价 9
        ///   · 草原 ↔ 沙漠：干旱梯度，代价 8
        ///   · 森林 ↔ 草原：常见过渡，代价 3
        /// </summary>
        private static readonly float[,] Trans = BuildMatrix();

        private static float[,] BuildMatrix()
        {
            const int N = (int)Kind.Mystic + 1;
            var m = new float[N, N];

            // 默认：同类 1，异类 5
            for (int i = 0; i < N; i++)
                for (int j = 0; j < N; j++)
                    m[i, j] = (i == j) ? 1f : 5f;

            int TForest = (int)Kind.ForestTemperate;
            int JForest = (int)Kind.ForestTropical;
            int Grass = (int)Kind.Grass;
            int Desert = (int)Kind.Desert;
            int Ice = (int)Kind.Ice;
            int Swamp = (int)Kind.Swamp;
            int Mount = (int)Kind.Mountain;
            int Mystic = (int)Kind.Mystic;
            int None = (int)Kind.None;

            void Set(int a, int b, float v) { m[a, b] = v; m[b, a] = v; }

            // 温带森林
            Set(TForest, JForest, 9f);    // 气候带剧变
            Set(TForest, Grass, 3f);      // 常见过渡
            Set(TForest, Desert, 10f);
            Set(TForest, Ice, 12f);
            Set(TForest, Swamp, 4f);
            Set(TForest, Mount, 6f);

            // 热带雨林
            Set(JForest, Grass, 5f);      // 雨林→稀树草原
            Set(JForest, Desert, 10f);
            Set(JForest, Ice, 14f);
            Set(JForest, Swamp, 5f);
            Set(JForest, Mount, 7f);

            // 草原
            Set(Grass, Desert, 8f);       // 干旱梯度，核心边界
            Set(Grass, Ice, 10f);
            Set(Grass, Swamp, 4f);
            Set(Grass, Mount, 5f);

            // 沙漠
            Set(Desert, Ice, 12f);
            Set(Desert, Swamp, 12f);
            Set(Desert, Mount, 6f);

            // 冰原
            Set(Ice, Swamp, 12f);
            Set(Ice, Mount, 10f);

            // 沼泽 / 山地
            Set(Swamp, Mount, 8f);

            // 特殊群系与一切都有中等代价（不成为主要边界）
            for (int i = 0; i < N; i++)
            {
                if (i == Mystic) continue;
                m[Mystic, i] = m[i, Mystic] = 4f;
            }

            // None（读不到 tags）：用中性代价，不制造假边界
            for (int i = 0; i < N; i++)
            {
                if (i == None) continue;
                m[None, i] = m[i, None] = 2.5f;
            }
            m[None, None] = 1f;

            return m;
        }

        /// <summary>两种类别间的转移代价。</summary>
        public static float VegCost(Kind pFrom, Kind pTo)
        {
            try { return Trans[(int)pFrom, (int)pTo]; }
            catch { return 1f; }
        }

        // ═══════════ 综合穿越代价 ═══════════

        /// <summary>
        /// 从 pFrom 走到 pTo 的代价。
        ///
        /// 组成：
        ///   · 植被转移代价（查表）
        ///   · 地形起伏（丘陵 4 / 高山 20）
        ///   · 窄陆地（15，取最大值而非累加，避免过度放大）
        /// </summary>
        public static float StepCost(WorldTile pFrom, WorldTile pTo, Kind pFromKind)
        {
            if (pTo == null) return 9999f;
            try
            {
                if (pTo.is_liquid) return 9999f;   // 水域绝对边界

                Kind kTo = Classify(pTo);

                // 植被转移
                float cost = VegCost(pFromKind, kTo);

                // 地形起伏
                try
                {
                    TileRank rank = pTo.main_type.rank_type;
                    if (rank == TileRank.High) cost += COST_MOUNTAIN;
                    else if (rank == TileRank.Low) cost += COST_HILL;
                }
                catch { }

                // 窄陆地：取最大值，不累加
                if (IsNarrow(pTo))
                    cost = Mathf.Max(cost, COST_NARROW);

                return cost;
            }
            catch
            {
                return 9999f;
            }
        }

        // ═══════════ 窄陆地检测 ═══════════

        /// <summary>
        /// 判断一个陆地格是否位于「窄处」（地峡、咽喉）。
        ///
        /// 规则：东西两侧、或南北两侧，都在 NARROW_THRESHOLD 格内遇到水。
        /// </summary>
        public static bool IsNarrow(WorldTile pTile)
        {
            if (pTile == null) return false;
            try
            {
                if (pTile.is_liquid) return false;

                bool east = WaterWithin(pTile, 1, 0, NARROW_THRESHOLD);
                bool west = WaterWithin(pTile, -1, 0, NARROW_THRESHOLD);
                if (east && west) return true;

                bool north = WaterWithin(pTile, 0, 1, NARROW_THRESHOLD);
                bool south = WaterWithin(pTile, 0, -1, NARROW_THRESHOLD);
                if (north && south) return true;

                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>从 pTile 沿方向 (dx,dy) 走最多 pSteps 格，是否遇到水。</summary>
        private static bool WaterWithin(WorldTile pTile, int pDx, int pDy, int pSteps)
        {
            WorldTile cur = pTile;
            for (int i = 0; i < pSteps; i++)
            {
                cur = Step(cur, pDx, pDy);
                if (cur == null) return true;        // 地图边缘也算水
                if (cur.is_liquid) return true;
            }
            return false;
        }

        private static WorldTile Step(WorldTile pTile, int pDx, int pDy)
        {
            if (pTile == null) return null;
            try
            {
                if (pDx > 0) return pTile.tile_right;
                if (pDx < 0) return pTile.tile_left;
                if (pDy > 0) return pTile.tile_up;
                return pTile.tile_down;
            }
            catch
            {
                return null;
            }
        }
    }
}
