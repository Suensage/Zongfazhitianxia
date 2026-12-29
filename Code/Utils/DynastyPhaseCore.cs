namespace Chinese_Name.utils;

using System;
using System.Collections.Generic;
using Chinese_Name.constants;

internal sealed class DynastyPhaseObservationValue
{
    internal int year = -1;
    internal long land = -1, population = -1;
    // 2026-12-26 王朝周期律：与既有阶段同一条年度观察；千分数，旧档缺省0。
    internal int elitePressurePermille, fiscalDistressPermille, lowConfidenceFiscal;
}

internal sealed class DynastyPhaseState
{
    internal int phase = DynastyPhaseCore.Inherited, pendingPhase, confirmationYears;
    internal int lastObservedYear = -1;
    internal int firstImperialClaimYear = -1;
    internal long stableLand = -1, stablePopulation = -1, troughLand = -1, troughPopulation = -1;
    internal int elitePressurePermille, fiscalDistressPermille, lowConfidenceFiscal;
    internal readonly List<DynastyPhaseObservationValue> observations = new();
}

internal static class DynastyPhaseCore
{
    internal const int EvidenceVersion = 4;
    internal const int Unknown = 0, Pacification = 1, Prosperity = 2, Consolidation = 3,
        Decline = 4, Revival = 5, Crisis = 6, Inherited = 7;

    internal static int LoyaltyBonus(int phase) => phase switch
    {
        Prosperity => LineageRules.DYNASTY_PHASE_LOYALTY_PROSPERITY,
        Consolidation => LineageRules.DYNASTY_PHASE_LOYALTY_CONSOLIDATION,
        Decline => LineageRules.DYNASTY_PHASE_LOYALTY_DECLINE,
        Revival => LineageRules.DYNASTY_PHASE_LOYALTY_REVIVAL,
        Crisis => LineageRules.DYNASTY_PHASE_LOYALTY_CRISIS,
        _ => LineageRules.DYNASTY_PHASE_LOYALTY_INHERITED
    };

    internal static int InheritPhase(int phase) => IsDistressed(phase) ? phase : Inherited;

    internal static int FromLegacy(int phase) => phase >= Prosperity && phase <= Inherited ? phase : Inherited;

    internal static int ImperialBonus(bool imperial) => imperial ? LineageRules.DYNASTY_PHASE_LOYALTY_IMPERIAL : 0;

    internal static int PacificationBonus(bool imperial, int firstClaimYear, int year) =>
        imperial && InPacification(firstClaimYear, year)
            ? LineageRules.DYNASTY_PHASE_LOYALTY_PACIFICATION : 0;

    internal static bool IsDistressed(int phase) => phase == Decline || phase == Crisis;

    internal static bool InPacification(int firstClaimYear, int year) =>
        firstClaimYear >= 0 && year >= firstClaimYear &&
        (long)year - firstClaimYear < LineageRules.DYNASTY_PHASE_PACIFICATION_MIN_YEARS;

    internal static void BeginImperial(DynastyPhaseState state, int year)
    {
        state.phase = Pacification;
        state.firstImperialClaimYear = year;
        state.lastObservedYear = -1;
        state.stableLand = state.stablePopulation = state.troughLand = state.troughPopulation = -1;
        state.observations.Clear();
        ClearPending(state);
    }

    private static int Candidate(DynastyPhaseState state, DynastyPhaseObservationValue point, DynastyPhaseObservationValue fiveYearsAgo)
    {
        decimal? land = Ratio(point.land, state.stableLand);
        decimal? pop = Ratio(point.population, state.stablePopulation);
        decimal? lastLand = Change(point.land, fiveYearsAgo?.land ?? -1);
        decimal? lastPop = Change(point.population, fiveYearsAgo?.population ?? -1);
        if (land < LineageRules.DYNASTY_PHASE_CRISIS_LAND || pop < LineageRules.DYNASTY_PHASE_CRISIS_POPULATION)
            return FiscalCandidate(state, point, Crisis);
        if (land < LineageRules.DYNASTY_PHASE_DECLINE_LAND || pop < LineageRules.DYNASTY_PHASE_DECLINE_POPULATION ||
            lastLand <= LineageRules.DYNASTY_PHASE_DECLINE_LAND_CHANGE || lastPop <= LineageRules.DYNASTY_PHASE_DECLINE_POPULATION_CHANGE)
            return FiscalCandidate(state, point, state.phase == Crisis ? Crisis : Decline);

        if (IsDistressed(state.phase))
        {
            // A zero trough still permits the other dimension to prove positive growth.
            if (land >= LineageRules.DYNASTY_PHASE_RECOVERY_RATIO && pop >= LineageRules.DYNASTY_PHASE_RECOVERY_RATIO &&
                ((Change(point.land, state.troughLand) >= LineageRules.DYNASTY_PHASE_REVIVAL_CHANGE &&
                    state.troughPopulation >= 0 && point.population >= state.troughPopulation) ||
                (Change(point.population, state.troughPopulation) >= LineageRules.DYNASTY_PHASE_REVIVAL_CHANGE &&
                    state.troughLand >= 0 && point.land >= state.troughLand)))
                return FiscalCandidate(state, point, Revival);
            return FiscalCandidate(state, point, state.phase);
        }

        if (land >= LineageRules.DYNASTY_PHASE_PROSPERITY_RATIO && pop >= LineageRules.DYNASTY_PHASE_PROSPERITY_RATIO &&
            ((lastLand >= LineageRules.DYNASTY_PHASE_PROSPERITY_CHANGE && lastPop >= -LineageRules.DYNASTY_PHASE_STABLE_CHANGE) ||
             (lastPop >= LineageRules.DYNASTY_PHASE_PROSPERITY_CHANGE && lastLand >= -LineageRules.DYNASTY_PHASE_STABLE_CHANGE)))
            return FiscalCandidate(state, point, Prosperity);
        if (land >= LineageRules.DYNASTY_PHASE_RECOVERY_RATIO && pop >= LineageRules.DYNASTY_PHASE_RECOVERY_RATIO &&
            WithinStableChange(lastLand) && WithinStableChange(lastPop))
            return FiscalCandidate(state, point, Consolidation);
        return FiscalCandidate(state, point, state.phase);
    }

    /// <summary>
    /// 2026-12-26 王朝周期律合流：先保留既有土地/人口候选，再叠加财政证据。
    /// E/H全年未达门槛时结果与旧版Candidate逐分支完全一致。
    /// 财政只把已出平定的正常阶段推向衰落/危亡，并扣住未恢复财政的中兴；不改Pacification/Inherited/Unknown。
    /// </summary>
    private static int FiscalCandidate(DynastyPhaseState state, DynastyPhaseObservationValue point, int structural)
    {
        int current = state.phase;
            int e = ClampPermille(point.elitePressurePermille);
            int h = ClampPermille(point.fiscalDistressPermille);
            // 2026-12-27 数值平衡：单城/零人口样本的E/H仅保留观测，不允许触发或压制财政阶段。
            // 实机中全部H≥400样本都来自这类低置信国；它们仍走原有的土地/人口结构规则。
            if (point.lowConfidenceFiscal != 0) return structural;
            // 2026-12-27 数值平衡第五轮验收：H在真实欠付危机中只尖峰两年(431→510)，补款即回0，连续3年永不成立。
            // 保留原双门槛；严重困窘独立通道：当前H≥400或上一年H≥400（仅稳健样本）可延续衰落候选；
            // H≥850可把已衰落升为危机。仍累计3年确认；单独尖峰只延续到下一年，不足3次仍不触发。
            bool severeH = h >= LineageRules.DYNASTY_PHASE_FISCAL_SEVERE_DECLINE_STRESS;
            if (!severeH)
            {
                for (int i = state.observations.Count - 1; i >= 0; i--)
                {
                    DynastyPhaseObservationValue prev = state.observations[i];
                    if (prev.year < point.year - 1) break;
                    if (prev.year == point.year - 1 && prev.lowConfidenceFiscal == 0 &&
                        prev.fiscalDistressPermille >= LineageRules.DYNASTY_PHASE_FISCAL_SEVERE_DECLINE_STRESS)
                    { severeH = true; break; }
                }
            }
            bool fiscalDecline = (e >= LineageRules.DYNASTY_PHASE_FISCAL_DECLINE_ELITE &&
                h >= LineageRules.DYNASTY_PHASE_FISCAL_DECLINE_DISTRESS) || severeH;
            bool fiscalCrisis = (e >= LineageRules.DYNASTY_PHASE_FISCAL_CRISIS_ELITE &&
                h >= LineageRules.DYNASTY_PHASE_FISCAL_CRISIS_DISTRESS) || h >= LineageRules.DYNASTY_PHASE_FISCAL_SEVERE_CRISIS_STRESS;
        bool fiscalRecovered = h <= LineageRules.DYNASTY_PHASE_FISCAL_REVIVAL_DISTRESS &&
                               e <= LineageRules.DYNASTY_PHASE_FISCAL_REVIVAL_ELITE;

        if (current == Unknown || current == Inherited || current == Pacification)
            return structural; // 新朝观察/承袭/平定缓冲不因财政被硬改；原有结构规则仍照常。

        if (current == Crisis)
        {
            if (structural == Revival) return fiscalRecovered ? Revival : Crisis;
            return Crisis;
        }
        if (current == Decline)
        {
            if (structural == Revival) return fiscalRecovered ? Revival : (fiscalCrisis ? Crisis : Decline);
            if (structural == Crisis) return Crisis;
            return fiscalCrisis ? Crisis : Decline;
        }

        // 既有结构已经判定衰落/危亡，保持原判定，不因财政尚好而逆转。
        if (structural == Crisis) return Crisis;
        if (structural == Decline) return Decline;

        // 鼎盛/守成/中兴等正常阶段：高集中且已出现真实支付困窘，财政可先于人口/土地转衰落。
        if (fiscalDecline && (current == Prosperity || current == Consolidation || current == Revival))
            return Decline;
        return structural;
    }

    private static int ClampPermille(int pValue)
    {
        if (pValue < 0) return 0;
        if (pValue > 1000) return 1000;
        return pValue;
    }

    internal static bool Observe(DynastyPhaseState state, DynastyPhaseObservationValue point)
    {
        if (point.year < 0 || point.year <= state.lastObservedYear) return false;
        if (point.year != state.lastObservedYear + 1)
        {
            ClearPending(state);
            state.observations.Clear();
        }
        state.lastObservedYear = point.year;
        state.elitePressurePermille = ClampPermille(point.elitePressurePermille);
        state.fiscalDistressPermille = ClampPermille(point.fiscalDistressPermille);
        state.lowConfidenceFiscal = point.lowConfidenceFiscal;
        int baselineYear = point.year - LineageRules.DYNASTY_PHASE_HISTORY_YEARS;
        state.observations.RemoveAll(p => p.year < baselineYear);
        state.observations.Add(point);
        UpdateStableScale(state);
        // Imperial observation has its own start; an ordinary candidate cannot
        // end the established pacification period or pre-load its exit streak.
        if (InPacification(state.firstImperialClaimYear, point.year))
        {
            state.phase = Pacification;
            ClearPending(state);
            return true;
        }
        if (IsDistressed(state.phase)) UpdateTrough(state, point);

        // Missing observations split the candidate streak and the comparison window.
        if (point.land < 0 || point.population < 0)
        {
            ClearPending(state);
            return true;
        }

        DynastyPhaseObservationValue baseline =
            state.observations.Count == LineageRules.DYNASTY_PHASE_OBSERVATIONS &&
            state.observations.TrueForAll(IsComplete) ? state.observations[0] : null;
        int next = Candidate(state, point, baseline);
        if (next == state.phase) { ClearPending(state); return true; }
        if (next != state.pendingPhase)
        {
            state.pendingPhase = next;
            state.confirmationYears = 0;
        }
        if (++state.confirmationYears >= LineageRules.DYNASTY_PHASE_CONFIRMATION_YEARS)
        {
            if (IsDistressed(next) && !IsDistressed(state.phase)) UpdateTrough(state, point);
            if (!IsDistressed(next)) state.troughLand = state.troughPopulation = -1;
            state.phase = next;
            ClearPending(state);
        }
        return true;
    }

    internal static void UpdateStableScale(DynastyPhaseState state)
    {
        int count = state.observations.Count;
        int window = LineageRules.DYNASTY_PHASE_HISTORY_YEARS;
        if (count < window) return;
        long land = long.MaxValue, population = long.MaxValue;
        int firstYear = state.observations[count - window].year;
        for (int i = 0; i < window; i++)
        {
            DynastyPhaseObservationValue sample = state.observations[count - window + i];
            if (sample.year != firstYear + i) return;
            land = Math.Min(land, sample.land);
            population = Math.Min(population, sample.population);
        }
        state.stableLand = Math.Max(state.stableLand, land);
        state.stablePopulation = Math.Max(state.stablePopulation, population);
    }

    private static void UpdateTrough(DynastyPhaseState state, DynastyPhaseObservationValue point)
    {
        if (point.land >= 0 && (state.troughLand < 0 || point.land < state.troughLand)) state.troughLand = point.land;
        if (point.population >= 0 && (state.troughPopulation < 0 || point.population < state.troughPopulation))
            state.troughPopulation = point.population;
    }

    private static bool IsComplete(DynastyPhaseObservationValue point) => point.land >= 0 && point.population >= 0;
    private static decimal? Ratio(long current, long baseline) => current >= 0 && baseline > 0 ? (decimal)current / baseline : null;
    private static decimal? Change(long current, long baseline) => Ratio(current, baseline) - 1m;
    private static bool WithinStableChange(decimal? change) =>
        change >= -LineageRules.DYNASTY_PHASE_STABLE_CHANGE && change <= LineageRules.DYNASTY_PHASE_STABLE_CHANGE;

    private static void ClearPending(DynastyPhaseState state)
    {
        state.pendingPhase = Unknown;
        state.confirmationYears = 0;
    }
}
