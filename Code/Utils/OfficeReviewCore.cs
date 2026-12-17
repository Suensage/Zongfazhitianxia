using System;

namespace Chinese_Name.utils
{
    /// <summary>
    /// 2026-12-18 官僚重构 P0：汉制秩 / 考课 的纯规则（不引游戏类型，可 sim）。
    ///
    /// 秩（3 档）：1=二千石（首都 或 人口≥25）｜2=千石（人口≥12）｜3=六百石（其余）。
    /// 考课：人口 Δ 35% + 粮 Δ 25% + 金 Δ 25% + 安定 15%；Δ 夹 ±30%；
    ///       甲 ≥ +8 ｜ 乙 ≥ 0 ｜ 丙 ≥ −8 ｜ 丁 < −8。
    /// </summary>
    public static class OfficeReviewCore
    {
        // ── 秩 ──
        public const int RANK_2000_POP = 25;
        public const int RANK_1000_POP = 12;

        /// <summary>1=二千石 2=千石 3=六百石。</summary>
        public static int RankOf(int pPop, bool pCapital)
        {
            if (pCapital || pPop >= RANK_2000_POP) return 1;
            if (pPop >= RANK_1000_POP) return 2;
            return 3;
        }

        /// <summary>2026-12-18 验收后：相对秩（按当年全国人口四分位）——首都 或 ≥q75 → 二千石；≥q25 → 千石；其余 六百石。
        /// 原来固定阈值（25/12）在 45 城大局里 95% 都成了二千石 → 改用相对分位，保证有区分度。</summary>
        public static int RankByQuantile(int pPop, bool pCapital, int pQ25, int pQ75, bool pUseQuantile)
        {
            if (!pUseQuantile) return RankOf(pPop, pCapital);
            // 2026-12-18 报错修后续：10 城小国里 8 个首都 → 「首都=二千石」使秩退化成 9 二千石 + 1 六百石，迁/贬无从发生。
            // 改为：四分位为主；首都只在掉到六百石时抬为千石（保底），不再无条件二千石。
            if (pPop >= pQ75) return 1;
            if (pPop >= pQ25) return 2;
            if (pCapital) return 2;
            return 3;
        }

        public static string RankName(int pRank)
        {
            switch (pRank)
            {
                case 1: return "二千石";
                case 2: return "千石";
                case 3: return "六百石";
                default: return "未定";
            }
        }

        public static string GradeName(int pGrade)
        {
            switch (pGrade)
            {
                case 1: return "甲";
                case 2: return "乙";
                case 3: return "丙";
                case 4: return "丁";
                default: return "未考";
            }
        }

        // ── 考课 ──
        public const int W_POP = 35;
        public const int W_FOOD = 25;
        public const int W_GOLD = 25;
        public const int W_STABLE = 15;
        public const int GRADE_A = 8;
        public const int GRADE_B = 0;
        public const int GRADE_C = -8;
        public const double RATE_CLAMP = 0.30;

        /// <summary>年际变化率，夹在 ±30%。</summary>
        public static double Rate(int pNow, int pPrev)
        {
            int denom = pPrev > 0 ? pPrev : 1;
            double r = (pNow - pPrev) / (double)denom;
            if (r > RATE_CLAMP) r = RATE_CLAMP;
            if (r < -RATE_CLAMP) r = -RATE_CLAMP;
            return r;
        }

        /// <summary>上计 raw 分：35*人口率 + 25*粮率 + 25*金率 + 安定(0 或 −15)。</summary>
        public static double Raw(int pPop0, int pPop1, int pFood0, int pFood1,
            int pGold0, int pGold1, bool pStable)
        {
            return W_POP * Rate(pPop1, pPop0)
                 + W_FOOD * Rate(pFood1, pFood0)
                 + W_GOLD * Rate(pGold1, pGold0)
                 + (pStable ? 0 : -W_STABLE);
        }

        /// <summary>1=甲 2=乙 3=丙 4=丁。</summary>
        public static int GradeOf(double pRaw)
        {
            if (pRaw >= GRADE_A) return 1;
            if (pRaw >= GRADE_B) return 2;
            if (pRaw >= GRADE_C) return 3;
            return 4;
        }
    }
}
