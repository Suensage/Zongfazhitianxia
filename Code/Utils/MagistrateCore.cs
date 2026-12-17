using System.Collections.Generic;

namespace Chinese_Name.utils
{
    /// <summary>
    /// 一名候选太守的全部判据。只装纯数据，由 MagistrateService 从 Actor 翻译过来，
    /// 本文件因此可以被 Tools/sim 直链，不需要游戏类型（宪法 2.7）。
    /// </summary>
    public readonly struct MagistrateCandidate
    {
        public readonly long Id;
        public readonly bool Adult;
        public readonly bool Female;
        public readonly bool Resident;
        public readonly bool RoyalClan;
        public readonly bool RoyalInLaw;
        public readonly int Stewardship;
        public readonly int Age;
        /// <summary>2026-12-18 官僚重构：任官年数（仕年，累计；离任保留）。</summary>
        public readonly int ServedYears;
        /// <summary>2026-12-18 官僚重构：最近一次考课等第（1甲 2乙 3丙 4丁；0=未考）。</summary>
        public readonly int LastGrade;

        public MagistrateCandidate(long pId, bool pAdult, bool pFemale, bool pResident,
            bool pRoyalClan, bool pRoyalInLaw, int pStewardship, int pAge,
            int pServedYears = 0, int pLastGrade = 0)
        {
            Id = pId;
            Adult = pAdult;
            Female = pFemale;
            Resident = pResident;
            RoyalClan = pRoyalClan;
            RoyalInLaw = pRoyalInLaw;
            Stewardship = pStewardship;
            Age = pAge;
            ServedYears = pServedYears;
            LastGrade = pLastGrade;
        }
    }

    /// <summary>
    /// 太守任命的纯规则（宪法 2.7）：资格硬门 + 确定性次序。
    ///
    /// 硬门（2.7.2）：在世由调用方过滤，这里只判成年、族法性别、非国王、非现任太守。
    /// 次序（2.7.3，2026-12-18 官僚重构 P0）：评分制——
    ///   管理×2 + 出身（宗室 +6 / 姻亲 +3 / 本城居民 +2）+ 考课（甲+8 乙+5 丙+2 丁−4）+ 资历 min(5, 仕年/2)。
    ///   同分：管理 → 年龄 → id。旧「血统优先」序保留在 BetterLegacy 里备查（已不使用）。
    /// 普通外城居民不入候选，无族本城居民仍可凭才任职。
    /// </summary>
    public static class MagistrateCore
    {
        /// <summary>没有合格人选时的返回值。</summary>
        public const long None = -1L;

        /// <summary>族法性别门：平权法度男女皆可，父系只许男性（2.7.2）。</summary>
        public static bool SexAllowed(bool pFemale, bool pEqualLaw)
        {
            return pEqualLaw || !pFemale;
        }

        /// <summary>在位者是否仍合资格；不合即须改任（2.7.4）。</summary>
        public static bool KeepsSeat(bool pAdult, bool pFemale, bool pEqualLaw, bool pIsKing)
        {
            return pAdult && !pIsKing && SexAllowed(pFemale, pEqualLaw);
        }

        public static bool Eligible(MagistrateCandidate pCandidate, bool pEqualLaw,
            long pKingId, long pLeaderId)
        {
            if (pCandidate.Id < 0L) return false;
            if (!pCandidate.Adult) return false;
            if (!SexAllowed(pCandidate.Female, pEqualLaw)) return false;
            if (pCandidate.Id == pKingId) return false;
            if (pCandidate.Id == pLeaderId) return false;
            if (!pCandidate.RoyalClan && !pCandidate.RoyalInLaw && !pCandidate.Resident) return false;
            return true;
        }

        // ── 2026-12-18 官僚重构 P0：评分（汉制秩石 / 宗室 +6 / 考课 / 资历）──
        public const int SCORE_STEWARD_MULT = 2;
        public const int SCORE_ROYAL = 10;   // 2026-12-18 验收：+6 时宗室仅 7–21%（目标 40–60%）→ 调 +10
        public const int SCORE_INLAW = 3;
        public const int SCORE_RESIDENT = 2;
        public const int SCORE_GRADE_A = 8;
        public const int SCORE_GRADE_B = 5;
        public const int SCORE_GRADE_C = 2;
        public const int SCORE_GRADE_D = -4;
        public const int SCORE_SENIORITY_CAP = 5;

        /// <summary>2026-12-18：评分制——能力 + 出身 + 考课 + 资历（纯函数，可 sim）。</summary>
        public static int Score(in MagistrateCandidate pCandidate)
        {
            int s = pCandidate.Stewardship * SCORE_STEWARD_MULT;
            if (pCandidate.RoyalClan) s += SCORE_ROYAL;
            else if (pCandidate.RoyalInLaw) s += SCORE_INLAW;
            else if (pCandidate.Resident) s += SCORE_RESIDENT;
            switch (pCandidate.LastGrade)
            {
                case 1: s += SCORE_GRADE_A; break;
                case 2: s += SCORE_GRADE_B; break;
                case 3: s += SCORE_GRADE_C; break;
                case 4: s += SCORE_GRADE_D; break;
            }
            int sen = pCandidate.ServedYears / 2;
            if (sen > SCORE_SENIORITY_CAP) sen = SCORE_SENIORITY_CAP;
            if (sen < 0) sen = 0;
            return s + sen;
        }

        /// <summary>按 2.7.3 的评分制选一人；无人合格返回 None（允许空缺，2.7.5）。</summary>
        public static long Pick(IReadOnlyList<MagistrateCandidate> pCandidates, bool pEqualLaw,
            long pKingId, long pLeaderId)
        {
            if (pCandidates == null) return None;

            bool has_best = false;
            MagistrateCandidate best = default(MagistrateCandidate);
            for (int i = 0; i < pCandidates.Count; i++)
            {
                MagistrateCandidate candidate = pCandidates[i];
                if (!Eligible(candidate, pEqualLaw, pKingId, pLeaderId)) continue;
                if (!has_best || BetterByScore(candidate, best))
                {
                    best = candidate;
                    has_best = true;
                }
            }

            return has_best ? best.Id : None;
        }

        /// <summary>只取直接婚姻的另一氏族；不沿姻亲链扩展（2.7.3）。</summary>
        public static long DirectMarriageClan(long pRoyalClanId, long pFromClanId, long pToClanId)
        {
            if (pRoyalClanId <= 0L || pFromClanId <= 0L || pToClanId <= 0L ||
                pFromClanId == pToClanId) return None;
            if (pFromClanId == pRoyalClanId) return pToClanId;
            if (pToClanId == pRoyalClanId) return pFromClanId;
            return None;
        }

        /// <summary>评分高者胜；同分：管理 → 年龄 → id（2026-12-18 官僚重构 P0）。</summary>
        public static bool BetterByScore(MagistrateCandidate pLeft, MagistrateCandidate pRight)
        {
            int ls = Score(pLeft), rs = Score(pRight);
            if (ls != rs) return ls > rs;
            if (pLeft.Stewardship != pRight.Stewardship) return pLeft.Stewardship > pRight.Stewardship;
            if (pLeft.Age != pRight.Age) return pLeft.Age > pRight.Age;
            return pLeft.Id < pRight.Id;
        }

        /// <summary>旧序（2026-12-18 前）：皇家氏族 → 直接姻亲 → 本城居民；同档管理 → 年龄 → id。保留备查。</summary>
        public static bool BetterLegacy(MagistrateCandidate pLeft, MagistrateCandidate pRight)
        {
            if (pLeft.RoyalClan != pRight.RoyalClan) return pLeft.RoyalClan;
            if (pLeft.RoyalInLaw != pRight.RoyalInLaw) return pLeft.RoyalInLaw;
            if (pLeft.Stewardship != pRight.Stewardship) return pLeft.Stewardship > pRight.Stewardship;
            if (pLeft.Age != pRight.Age) return pLeft.Age > pRight.Age;
            return pLeft.Id < pRight.Id;
        }
    }
}
