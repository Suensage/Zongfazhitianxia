namespace Chinese_Name.utils;

using System;
using System.Collections.Generic;
using Chinese_Name.constants;

internal sealed class DynastyPhaseObservationValue
{
    internal int year = -1;
    internal long land = -1, population = -1;
}

internal sealed class DynastyPhaseState
{
    internal int phase = DynastyPhaseCore.Inherited, pendingPhase, confirmationYears;
    internal int lastObservedYear = -1;
    internal int firstImperialClaimYear = -1;
    internal long stableLand = -1, stablePopulation = -1, troughLand = -1, troughPopulation = -1;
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
            return Crisis;
        if (land < LineageRules.DYNASTY_PHASE_DECLINE_LAND || pop < LineageRules.DYNASTY_PHASE_DECLINE_POPULATION ||
            lastLand <= LineageRules.DYNASTY_PHASE_DECLINE_LAND_CHANGE || lastPop <= LineageRules.DYNASTY_PHASE_DECLINE_POPULATION_CHANGE)
            return state.phase == Crisis ? Crisis : Decline;

        if (IsDistressed(state.phase))
        {
            // A zero trough still permits the other dimension to prove positive growth.
            if (land >= LineageRules.DYNASTY_PHASE_RECOVERY_RATIO && pop >= LineageRules.DYNASTY_PHASE_RECOVERY_RATIO &&
                ((Change(point.land, state.troughLand) >= LineageRules.DYNASTY_PHASE_REVIVAL_CHANGE &&
                    state.troughPopulation >= 0 && point.population >= state.troughPopulation) ||
                (Change(point.population, state.troughPopulation) >= LineageRules.DYNASTY_PHASE_REVIVAL_CHANGE &&
                    state.troughLand >= 0 && point.land >= state.troughLand)))
                return Revival;
            return state.phase;
        }

        if (land >= LineageRules.DYNASTY_PHASE_PROSPERITY_RATIO && pop >= LineageRules.DYNASTY_PHASE_PROSPERITY_RATIO &&
            ((lastLand >= LineageRules.DYNASTY_PHASE_PROSPERITY_CHANGE && lastPop >= -LineageRules.DYNASTY_PHASE_STABLE_CHANGE) ||
             (lastPop >= LineageRules.DYNASTY_PHASE_PROSPERITY_CHANGE && lastLand >= -LineageRules.DYNASTY_PHASE_STABLE_CHANGE)))
            return Prosperity;
        if (land >= LineageRules.DYNASTY_PHASE_RECOVERY_RATIO && pop >= LineageRules.DYNASTY_PHASE_RECOVERY_RATIO &&
            WithinStableChange(lastLand) && WithinStableChange(lastPop))
            return Consolidation;
        return state.phase;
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
