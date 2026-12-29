using System;
using System.Collections.Generic;
using System.Globalization;
using Chinese_Name.constants;
using Chinese_Name.debug;
using Chinese_Name.utils;
using ZongFaZhiExt.Economy;

namespace ZongFaZhiExt.UI
{
    /// <summary>王国状态页一行的城市级快照；用于人均储蓄与城际差距，不点名个人。</summary>
    internal sealed class KingdomCityState
    {
        public string name = "?";
        public int population, household, cityCredit;
        public double perCapita { get { return population > 0 ? household / (double)population : 0.0; } }
    }

    /// <summary>
    /// 2026-12-26 王国状态：现行王国的实时财政账户 + 最近完整年度税册。
    /// 只读；不建立新存档、不改原版经济。州/城人均储蓄用于看差距，不冒充个人普查。
    /// </summary>
    internal sealed class KingdomStateSnapshot
    {
        public long id;
        public string name = "?";
        public int cityCount, population, cityCredit, residentSavings, treasury, totalCredit;
        public string topCity = "—";
        public double topPerCapita, lowPerCapita, gini, topSharePct, topToMean, maxMinRatio;
        public bool hasHouseholdSpread;
        public int dormantCities, dormantSavings, dormantCityCredit;
        public string dormantCityNames = string.Empty;
        public int externalCities, externalSavings, externalCityCredit;
        public string externalCityNames = string.Empty;

        public bool hasAnnual;
        public int taxYear = -1;
        public int taxTotal, foodTax, landTax, pollTax, tradeTax, publicSpent;
        public int annualIncome, annualObligation, annualUnpaid, cashCoveragePermille;
        public int elitePressurePermille, fiscalDistressPermille;
        public int phase;
        public bool hasDynasty;
    }

    internal static class KingdomStateData
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static string Number(int pValue)
        {
            return pValue.ToString("N0", Inv);
        }

        public static string Percent(int pPermille)
        {
            return (pPermille / 10.0).ToString("0.0", Inv) + "%";
        }

        public static string PhaseName(int pPhase) => pPhase switch
        {
            DynastyPhaseCore.Pacification => "平定天下",
            DynastyPhaseCore.Prosperity => "鼎盛",
            DynastyPhaseCore.Consolidation => "守成",
            DynastyPhaseCore.Decline => "衰落",
            DynastyPhaseCore.Revival => "中兴",
            DynastyPhaseCore.Crisis => "危亡",
            DynastyPhaseCore.Inherited => "承袭",
            _ => "观察中"
        };

        /// <summary>只列当前存活、有数据的正常文明王国；流寇、野人国、已亡国不入现行清单。</summary>
        public static List<KingdomStateSnapshot> Collect(out string pError)
        {
            pError = null;
            var result = new List<KingdomStateSnapshot>();
            try
            {
                if (World.world == null || World.world.kingdoms == null || World.world.kingdoms.list == null)
                {
                    pError = "世界尚未就绪";
                    return result;
                }
                var kingdoms = World.world.kingdoms.list;
                for (int i = 0; i < kingdoms.Count; i++)
                {
                    Kingdom k = kingdoms[i];
                    if (k == null || k.data == null) continue;
                    try
                    {
                        bool wild = true, rekt = true, civ = false;
                        try { wild = k.wild; } catch { wild = true; }
                        try { rekt = k.isRekt(); } catch { rekt = true; }
                        try { civ = k.isCiv(); } catch { civ = false; }
                        if (wild || rekt || !civ) continue;
                    }
                    catch { continue; }

                    KingdomStateSnapshot row = Read(k);
                    if (row != null) result.Add(row);
                }
            }
            catch (Exception e)
            {
                pError = e.Message;
            }
            return result;
        }

        private static KingdomStateSnapshot Read(Kingdom pKingdom)
        {
            var s = new KingdomStateSnapshot();
            try { s.id = pKingdom.getID(); } catch { s.id = -1; }
            try { s.name = pKingdom.name ?? "?"; } catch { s.name = "?"; }
            try { s.treasury = Math.Max(0, EconomySystem.GetTreasury(pKingdom)); } catch { s.treasury = 0; }

            List<KingdomCityState> cities = new List<KingdomCityState>();
            List<City> sourceCities = null;
            try { sourceCities = pKingdom.cities; } catch { sourceCities = null; }
            if (sourceCities != null)
            {
                for (int i = 0; i < sourceCities.Count; i++)
                {
                    City c = sourceCities[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt()) continue; } catch { continue; }
                    int pop = 0;
                    try { pop = c.getPopulationPeople(); } catch { pop = 0; }
                    if (pop < 0) pop = 0;
                    var city = new KingdomCityState();
                    try { city.name = c.name ?? "?"; } catch { city.name = "?"; }
                    city.population = pop;
                    try { city.household = Math.Max(0, FiscalCreditSystem.GetHousehold(c)); } catch { city.household = 0; }
                    try { city.cityCredit = Math.Max(0, FiscalCreditSystem.GetCityCredit(c)); } catch { city.cityCredit = 0; }
                    cities.Add(city);
                    s.cityCount++;
                    s.population += pop;
                    s.cityCredit += city.cityCredit;
                    s.residentSavings += city.household;
                    if (pop <= 0 && (city.household > 0 || city.cityCredit > 0))
                    {
                        s.dormantCities++;
                        s.dormantSavings += city.household;
                        s.dormantCityCredit += city.cityCredit;
                        if (s.dormantCityNames.Length < 70)
                            s.dormantCityNames += (s.dormantCityNames.Length > 0 ? "、" : "") + city.name;
                    }
                }
            }
            // 已易主到非文明/无主、但最后责任文明仍是本国的失管账户：不计本国资产，仅提示E的保守压力。
            try
            {
                if (World.world != null && World.world.cities != null)
                {
                    foreach (City c in World.world.cities)
                    {
                        if (c == null || c.data == null) continue;
                        long owner = -1L;
                        try { c.data.get(FiscalCreditSystem.KeyLastCivilOwner, out owner, -1L); } catch { owner = -1L; }
                        if (owner != s.id) continue;
                        Kingdom current = null; try { current = c.kingdom; } catch { current = null; }
                        bool currentlyNormal = false;
                        try { currentlyNormal = current != null && current.data != null && !current.wild && current.isCiv(); } catch { currentlyNormal = false; }
                        if (currentlyNormal) continue;
                        int hh = 0, cc = 0;
                        try { hh = Math.Max(0, FiscalCreditSystem.GetHousehold(c)); } catch { hh = 0; }
                        try { cc = Math.Max(0, FiscalCreditSystem.GetCityCredit(c)); } catch { cc = 0; }
                        if (hh <= 0 && cc <= 0) continue;
                        s.externalCities++;
                        s.externalSavings += hh;
                        s.externalCityCredit += cc;
                        string cn = "?";
                        try { cn = c.name ?? "?"; } catch { }
                        if (s.externalCityNames.Length < 60)
                            s.externalCityNames += (s.externalCityNames.Length > 0 ? "、" : "") + cn;
                    }
                }
            }
            catch { s.externalCities = 0; s.externalSavings = 0; s.externalCityCredit = 0; }
            long safeTotal = (long)s.treasury + s.cityCredit + s.residentSavings;
            s.totalCredit = safeTotal > int.MaxValue ? int.MaxValue : (int)safeTotal;

            // 贫富差距只比较有居民的城，按居民数加权；全国合计仍含无人口城的居民账户。
            double totalPop = 0.0, positiveHH = 0.0;
            KingdomCityState top = null, low = null;
            for (int i = 0; i < cities.Count; i++)
            {
                KingdomCityState c = cities[i];
                if (c.population <= 0) continue;
                totalPop += c.population;
                positiveHH += c.household;
                if (top == null || c.household * (long)top.population > top.household * (long)c.population) top = c;
                if (low == null || c.household * (long)low.population < low.household * (long)c.population) low = c;
            }
            s.hasHouseholdSpread = totalPop > 0 && positiveHH > 0;
            if (top != null)
            {
                s.topCity = top.name;
                s.topPerCapita = top.perCapita;
                s.topSharePct = s.residentSavings > 0 ? top.household * 100.0 / s.residentSavings : 0.0;
                double mean = positiveHH / totalPop;
                s.topToMean = mean > 0 ? top.perCapita / mean : 0.0;
                if (low != null)
                {
                    s.lowPerCapita = low.perCapita;
                    s.maxMinRatio = low.perCapita > 0 ? top.perCapita / low.perCapita : 0.0;
                }
                if (cities.Count > 1 && positiveHH > 0)
                {
                    double numerator = 0.0;
                    for (int i = 0; i < cities.Count; i++)
                    {
                        KingdomCityState a = cities[i];
                        if (a.population <= 0) continue;
                        for (int j = 0; j < cities.Count; j++)
                        {
                            KingdomCityState b = cities[j];
                            if (b.population <= 0) continue;
                            numerator += (double)a.population * b.population * Math.Abs(a.perCapita - b.perCapita);
                        }
                    }
                    double denominator = 2.0 * totalPop * positiveHH;
                    if (denominator > 0) s.gini = Math.Max(0.0, Math.Min(1.0, numerator / denominator));
                }
            }

            DynastyFiscalSample f;
            if (FiscalCreditSystem.TryGetLatestDynastySample(pKingdom, out f))
            {
                s.hasAnnual = f.year >= 0;
                s.taxYear = f.year;
                s.taxTotal = Math.Max(0, f.taxTotal);
                s.foodTax = Math.Max(0, f.foodTax);
                s.landTax = Math.Max(0, f.landTax);
                s.pollTax = Math.Max(0, f.pollTax);
                s.tradeTax = Math.Max(0, f.tradeTax);
                s.publicSpent = Math.Max(0, f.publicSpent);
                s.annualIncome = Math.Max(0, f.annualIncome);
                s.annualObligation = Math.Max(0, f.annualObligation);
                s.annualUnpaid = Math.Max(0, f.annualUnpaid);
                s.cashCoveragePermille = Math.Max(0, Math.Min(1000, f.cashCoveragePermille));
                s.elitePressurePermille = Math.Max(0, Math.Min(1000, f.elitePressurePermille));
                s.fiscalDistressPermille = Math.Max(0, Math.Min(1000, f.fiscalDistressPermille));
            }

            try
            {
                CountryRecord country;
                if (s.id >= 0 && LineageLedger.TryGetCountry(s.id, out country) && country != null && country.Current() != null)
                {
                    DynastyPhaseRecord phase;
                    if (LineageLedger.TryGetDynastyPhase(s.id, country.Current().index, out phase) && phase != null)
                    {
                        s.phase = phase.phase;
                        s.hasDynasty = true;
                    }
                }
            }
            catch { s.hasDynasty = false; }
            return s;
        }
    }
}
