namespace Chinese_Name.lineage;

using System;
using System.Collections.Generic;
using Chinese_Name.constants;
using Chinese_Name.debug;
using Chinese_Name.utils;
using ZongFaZhiExt;
using ZongFaZhiExt.Economy;

/// <summary>按朝次结算实际观察，忠诚读面直接取已结算状态。</summary>
internal static class DynastyPhaseSystem
{
    private static object _world;
    private static int _year = -1;

    internal static void ResetWorldState()
    {
        _world = null;
        _year = -1;
    }

    internal static int LoyaltyFor(Kingdom kingdom)
    {
        int phase = TryCountry(kingdom, out CountryRecord country) ? DynastyPhaseCore.LoyaltyBonus(country.Current()?.phaseState?.phase ?? 0) : 0;
        // 2026-12-29 财政硬后果：真实未清欠账直接扣忠诚，独立于三年确认的王朝阶段。
        return phase - ZongFaZhiExt.Economy.FiscalArrearsLedger.CityLoyaltyPenalty(kingdom);
    }

    internal static int ImperialLoyaltyFor(Kingdom kingdom) =>
        DynastyPhaseCore.ImperialBonus(TryCountry(kingdom, out CountryRecord country) &&
            country.regime == ImperialClaimCore.RegimeEmpire);

    internal static int PacificationLoyaltyFor(Kingdom kingdom) =>
        TryCountry(kingdom, out CountryRecord country)
            ? Pacification(country, Date.getCurrentYear()) : 0;

        private static int Pacification(CountryRecord country, int year) =>
            DynastyPhaseCore.PacificationBonus(country.regime == ImperialClaimCore.RegimeEmpire,
                country.Current()?.phaseState?.firstImperialClaimYear ?? -1, year);

        /// <summary>
        /// 2026-12-28 统治成本：只取当前朝记录的元年，不把旧朝/国祚或朝次数当年限。
        /// 旧档元年失载或读面不可用时返回-1（当月不征朝龄附加；E附加仍独立可用）。
        /// </summary>
        internal static int CurrentDynastyAgeYears(Kingdom kingdom, int year)
        {
            if (year < 0 || !TryCountry(kingdom, out CountryRecord country)) return -1;
            DynastyRecord dynasty = country.Current();
            if (dynasty == null || dynasty.foundedYear < 0 || year < dynasty.foundedYear) return -1;
            return year - dynasty.foundedYear;
        }

        private static bool TryCountry(Kingdom kingdom, out CountryRecord country)
    {
        country = null;
        return LineageLedger.WorldReady && !LineageLedger.ReadOnly && kingdom?.data != null && !kingdom.isRekt() &&
            LineageLedger.TryGetCountry(kingdom.getID(), out country) && country != null && !country.HasEnded();
    }

    internal static void OnImperialClaim(Kingdom kingdom, CountryRecord country, int year)
    {
        if (!TryCountry(kingdom, out _) || country?.Current() == null || year < 0) return;
        DynastyPhaseRecord record = Initialize(country, year);
        if (record == null) return;
        if (record.firstImperialClaimYear < 0)
        {
            // This callback precedes the event write. An unbound prior reign may
            // already have claimed in this dynasty, so it cannot start a new clock.
            int prior = LineageLedger.FirstProvenImperialClaim(country.kingdomId, country.Current().index);
            int since = country.imperialSinceYear;
            int founded = country.Current().foundedYear;
            bool priorUnbound = since >= 0 && (founded < 0 || since >= founded) &&
                country.Current().foundingCause != DynastyFoundingCause.PartitionSuccession;
            if (prior >= 0 || !priorUnbound)
            {
                record.firstImperialClaimYear = prior >= 0 ? prior : year;
                DynastyPhaseState state = Read(record);
                DynastyPhaseCore.BeginImperial(state, record.firstImperialClaimYear);
                Write(record, state);
                record.initializedYear = record.firstImperialClaimYear;
                record.initializationSource = "ObservedFirstImperialClaim";
                LineageLedger.MarkDynastyPhaseDirty();
            }
        }
        RefreshLoyalty(kingdom);
    }

    internal static void RefreshAfterDynastyChange(Kingdom kingdom, int year)
    {
        if (!TryCountry(kingdom, out CountryRecord country) || country.Current() == null) return;
        DynastyPhaseRecord record = Initialize(country, year);
        if (record != null && record.fiscalLevyPending)
        {
            if (FiscalCreditSystem.DynastyFiscalEnabled)
            {
                FiscalCreditSystem.ApplyNewDynastyLevy(kingdom, year, record.inheritedElitePressurePermille);
                record.fiscalLevyPending = false;
                record.inheritedElitePressurePermille = 0;
                LineageLedger.MarkDynastyPhaseDirty();
            }
        }
        RefreshLoyalty(kingdom);
    }

    internal static void RefreshAfterDethrone(Kingdom kingdom) => RefreshLoyalty(kingdom);

    private static void RefreshLoyalty(Kingdom kingdom)
    {
        if (kingdom?.data == null || World.world?.cities == null) return;
        foreach (City city in World.world.cities)
            if (city != null && !city.isRekt() && city.kingdom == kingdom) city.getLoyalty(true);
    }

    internal static void Annual((int land, int population)? worldTotals = null)
    {
        if (!LineageLedger.WorldReady || LineageLedger.ReadOnly || World.world?.kingdoms == null) return;
        if (!ReferenceEquals(_world, World.world)) ResetWorldState();
        _world = World.world;
        int year = Date.getCurrentYear();
        if (year < 0 || year <= _year) return;
        var changed = new HashSet<long>();
        Dictionary<Kingdom, int> landByKingdom = CountLandRegions();
        bool dirty = false;
        foreach (Kingdom kingdom in World.world.kingdoms.list)
        {
            if (!TryCountry(kingdom, out CountryRecord country) || country.Current() == null) continue;
            DynastyPhaseRecord record = Initialize(country, year);
            if (record == null) continue;
            int priorYear = _year >= 0 ? _year : year - 1;
            if (Pacification(country, priorYear) != Pacification(country, year))
                changed.Add(kingdom.getID());
            if (record.lastObservedYear >= year) continue;

            DynastyPhaseState state = Read(record);
            int land = landByKingdom == null ? -1 : landByKingdom.GetValueOrDefault(kingdom);
            long population = -1;
            try { population = kingdom.getPopulationPeople(); }
            catch (Exception e) { UnityEngine.Debug.LogWarning("[CN_DynastyPhase] 人口采样失载：" + e.Message); }
            DynastyFiscalSample fiscal;
            bool hasFiscal = FiscalCreditSystem.TryGetLatestDynastySample(kingdom, out fiscal);
            if (DynastyPhaseCore.Observe(state, new DynastyPhaseObservationValue
                { year = year, land = land, population = population,
                    elitePressurePermille = hasFiscal ? fiscal.elitePressurePermille : 0,
                    fiscalDistressPermille = hasFiscal ? fiscal.fiscalDistressPermille : 0,
                    lowConfidenceFiscal = hasFiscal && fiscal.lowConfidence ? 1 : 0 }))
            {
                if (record.phase != state.phase) changed.Add(kingdom.getID());
                Write(record, state);
                dirty = true;
                if (hasFiscal) LogFiscal(kingdom, record, state, fiscal);
            }
        }
        if (dirty) LineageLedger.MarkDynastyPhaseDirty();
        _year = year;
        if (changed.Count == 0 || World.world.cities == null) return;
        foreach (City city in World.world.cities)
            if (city != null && !city.isRekt() && city.kingdom?.data != null && changed.Contains(city.kingdom.getID()))
                city.getLoyalty(true);
    }

    private static Dictionary<Kingdom, int> CountLandRegions()
    {
        var zones = World.world.zone_calculator?.zones;
        if (zones == null) return null;

        var counts = new Dictionary<Kingdom, int>();
        foreach (TileZone zone in zones)
        {
            Kingdom owner = zone?.city?.kingdom;
            if (owner != null && zone.tiles_with_ground > 0)
                counts[owner] = counts.GetValueOrDefault(owner) + 1;
        }
        return counts;
    }

    private static DynastyPhaseRecord Initialize(CountryRecord country, int year)
    {
        DynastyRecord dynasty = country.Current();
        DynastyPhaseRecord record = LineageLedger.EnsureDynastyPhase(country.kingdomId, dynasty.index);
        if (record == null || record.evidenceVersion >= DynastyPhaseCore.EvidenceVersion) return record;

        record.Migrate(dynasty, LineageLedger.FirstProvenImperialClaim(country.kingdomId, dynasty.index));
        if (record.initializedYear < 0)
        {
            record.initializedYear = year;
            record.initializationSource = "ObservedDynasty";
        }
        LineageLedger.MarkDynastyPhaseDirty();
        return record;
    }

    private static DynastyPhaseState Read(DynastyPhaseRecord record)
    {
        var state = new DynastyPhaseState
        {
            phase = record.phase, pendingPhase = record.pendingPhase, confirmationYears = record.confirmationYears,
            lastObservedYear = record.lastObservedYear, stableLand = record.stableLand,
            firstImperialClaimYear = record.firstImperialClaimYear,
            stablePopulation = record.stablePopulation, troughLand = record.troughLand,
            troughPopulation = record.troughPopulation,
            elitePressurePermille = record.elitePressurePermille,
            fiscalDistressPermille = record.fiscalDistressPermille
        };
        if (record.observations != null)
            foreach (DynastyPhaseObservation p in record.observations)
                if (p != null) state.observations.Add(new DynastyPhaseObservationValue
                { year = p.year, land = p.landRegions, population = p.population,
                    elitePressurePermille = p.elitePressurePermille,
                    fiscalDistressPermille = p.fiscalDistressPermille,
                    lowConfidenceFiscal = p.lowConfidenceFiscal });
        return state;
    }

    private static void Write(DynastyPhaseRecord record, DynastyPhaseState state)
    {
        record.phase = state.phase;
        record.pendingPhase = state.pendingPhase;
        record.confirmationYears = state.confirmationYears;
        record.lastObservedYear = state.lastObservedYear;
        record.stableLand = state.stableLand;
        record.stablePopulation = state.stablePopulation;
        record.troughLand = state.troughLand;
        record.troughPopulation = state.troughPopulation;
        record.elitePressurePermille = state.elitePressurePermille;
        record.fiscalDistressPermille = state.fiscalDistressPermille;
        record.lowConfidenceFiscal = state.lowConfidenceFiscal;
        List<DynastyPhaseObservation> previous = record.observations;
        var observations = new List<DynastyPhaseObservation>(state.observations.Count);
        foreach (DynastyPhaseObservationValue point in state.observations)
        {
            DynastyPhaseObservation sample = previous?.Find(p => p != null && p.year == point.year);
            if (sample == null) sample = new DynastyPhaseObservation { year = point.year };
            sample.landRegions = point.land;
            sample.population = point.population;
            sample.elitePressurePermille = point.elitePressurePermille;
            sample.fiscalDistressPermille = point.fiscalDistressPermille;
            sample.lowConfidenceFiscal = point.lowConfidenceFiscal;
            observations.Add(sample);
        }
        record.observations = observations;
    }

    private static string PhaseName(int pPhase) => pPhase switch
    {
        DynastyPhaseCore.Pacification => "Pacification",
        DynastyPhaseCore.Prosperity => "Prosperity",
        DynastyPhaseCore.Consolidation => "Consolidation",
        DynastyPhaseCore.Decline => "Decline",
        DynastyPhaseCore.Revival => "Revival",
        DynastyPhaseCore.Crisis => "Crisis",
        DynastyPhaseCore.Inherited => "Inherited",
        _ => "Unknown"
    };

    /// <summary>2026-12-26 王朝周期律：只读观测日志；真正阶段仍由DynastyPhaseCore写入与展示。</summary>
    private static void LogFiscal(Kingdom kingdom, DynastyPhaseRecord record, DynastyPhaseState state, DynastyFiscalSample s)
    {
        try
        {
            string pending = state.pendingPhase == DynastyPhaseCore.Unknown ? "-" :
                PhaseName(state.pendingPhase) + "x" + state.confirmationYears;
            string low = s.lowConfidence ? " single-city-low-confidence" : string.Empty;
            ExtLog.Info($"DynastyFinancialDiag: {s.year} 年 [{kingdom.name ?? "?"}] 朝次{record.initializedYear} 现有阶段={PhaseName(state.phase)} 待确认={pending} E千分数={s.elitePressurePermille} H千分数={s.fiscalDistressPermille} r千分数={s.rPermille} s千分数={s.savingsPermille} 城{s.cityCount} 活跃城{s.activeCities} 休眠城{s.dormantCities} 休眠居民{s.dormantSavings} 休眠城账{s.dormantCityCredit} 失管城{s.externalCities} 失管居民{s.externalSavings} 失管城账{s.externalCityCredit} 人口{s.population} 居民{s.household} 年度居民回流{s.annualIncome} 年度应付{s.annualObligation} 年度欠付{s.annualUnpaid} 现金{s.cash} 覆盖千分数{s.cashCoveragePermille} {ZongFaZhiExt.Economy.FiscalArrearsLedger.Summary(kingdom)}{low}");
        }
        catch (Exception e) { UnityEngine.Debug.LogWarning("[CN_DynastyPhase] 财政诊断异常：" + e.Message); }
    }
}
