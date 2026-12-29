using System;
using System.Collections.Generic;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Economy
{
    /// <summary>2026-12-26 王朝周期律：上一年度末按王国的只读财政观察；不写存档，旧档加载后重新积累。</summary>
    internal struct DynastyFiscalSample
    {
        public int year, elitePressurePermille, fiscalDistressPermille;
        public int rPermille, savingsPermille, cityCount, population, household;
        public int annualIncome, annualObligation, annualUnpaid, cash, cashCoveragePermille;
        // 2026-12-29：上一完整年度本国公共现金（国库+活跃城账）占本国全部财政信用的千分比。
        public int publicWealthSharePermille;
        // 王国状态页：最近一个完整财政年度的税入分项与公共支出，只读快照。
        public int taxTotal, foodTax, landTax, pollTax, tradeTax, publicSpent;
        // 持账城全集：零人口休眠城留在全口径总账并保守计入E压力，但不作为经营/人均分母。
        public int activeCities, dormantCities, dormantSavings, dormantCityCredit;
        // 已离正常文明、但最后责任王国仍存续的失管账户；只作保守E压力，不计旧国资产/人口/现金。
        public int externalCities, externalSavings, externalCityCredit;
        public bool lowConfidence;
    }

    internal sealed class AnnualKingdomFlow
    {
        public int income, obligation, paid, foodTax, landTax, pollTax, tradeTax, publicSpent;
    }

    internal sealed class CityCreditAccountSnapshot
    {
        public long id;
        public string name = "?";
        public int household, cityCredit;
    }

    internal sealed class TreasuryAccountSnapshot
    {
        public long id;
        public string name = "?";
        public int treasury;
    }

    /// <summary>
    /// 2026-12-25 全物财政结算（第一版闭环试点）。
    ///
    /// 口径：
    ///   · 原 vanill 实体 gold 仍是库存资源，但已不再是唯一“钱”。
    ///   · ext1_fiscal_credit（城账） / ext1_econ_household（居民） / ext1_econ_treasury（国库）
    ///     是同一套抽象财政信用，初始值0（旧档已有的居民/国库 virtual gold 原样承认为期初信用）。
    ///   · 城账只通过两处增加：①把超过生产/口粮储备的实物折价交给国库（发行信用）；
    ///     ②居民买粮/城际财政转移（信用回流，不是新发行）。
    ///   · 工资从城账发给居民；维护、官俸、军饷/战费从城账/国库划给居民账户，
    ///     不再把金币/粮凭空扣掉，形成“实物入库→信用→工资/政策支出→消费→税收”的闭环。
    ///   · 不可再生物资收进国库实物储备，不再被维护烧掉；城账支出只动信用。
    ///   · 第一版只改公共财政；原版金币市场交易与私人角色库存仍保留原逻辑。
    /// </summary>
    internal static class FiscalCreditSystem
    {
        public static bool Enabled = true;
        /// <summary>2026-12-26 王朝周期律总开关；关掉后不采E/H、不反馈、不清算，恢复旧经济底盘。</summary>
        public const bool DynastyFiscalEnabled = true;

        public const string KeyCityCredit = "ext1_fiscal_credit";
        public const string KeyReservePrefix = "ext1_fiscal_res_";

        /// <summary>
        /// 每城本地流动性目标（城账信用+居民信用软上限）。
        /// 低于此数才向国库折价出售剩余物资，补差而不是每年满额发行，防把库存变成无限现金。
        /// </summary>
        public const int CityCreditSoftCap = 20;
        // 2026-12-27 数值平衡第二轮：首轮181年多城H最高375仍未及400，E税蚀累计仅43、力度不足。
        // 保持只侵蚀稳健多城国田丁税实收；起点600→550、上限250→400‰，让持续高E更早形成现金缺口。
        public const int EliteTaxErosionStart = 550;
        public const int EliteTaxErosionMaxPermille = 400;
        // 新朝抄单单次超过上年年度应付8倍的部分不执行（仍保留原保护线/清算率/入国库40%）。
        public const int LevyAnnualObligationCap = 8;
        // 2026-12-27 数值平衡第五轮：首轮181年仅39次/46信用(32次仅1)、且奇数50%舍入使国库多年0。
        // 安全垫8→6年、高档起点24→16年，低档6→10‰、高档20→25‰，国库份额四舍五入。
        public const int SavingsLevyBufferYears = 6;
        public const int SavingsLevyHighYears = 16;
        public const int SavingsLevyLowPermille = 10;   // 超出安全垫至16年收入部分：每年1%
        public const int SavingsLevyHighPermille = 25;  // 超出16年收入部分：每年2.5%
        public const int SavingsLevyTreasurySharePermille = 250; // 2026-12-29：国库回血过强，500→250；其余按人口返还
        // 2026-12-29 首轮偏猛回调：E×1.5封顶1600，朝龄×1封顶500，富裕靡费减半且须老国+有储备。
        public const int RulingCostElitePermilleNumerator = 3;
        public const int RulingCostElitePermilleDenominator = 2;
        public const int RulingCostEliteCapPermille = 1600;
        public const int RulingCostAgePermilleNumerator = 1;
        public const int RulingCostAgePermilleDenominator = 1;
        public const int RulingCostAgeCapPermille = 500;
        public const int RulingCostWealthStartPermille = 150;
        public const int RulingCostWealthPermillePerPoint = 4;
        public const int RulingCostWealthCapPermille = 800;
        public const int RulingCostWealthAgeStartYears = 20;
        public const int RulingCostWealthAgeRampYears = 80;
        public const int RulingCostWealthReserveYears = 3;
        public const int RulingCostTotalCapPermille = 4000;
        // 2026-12-29 统一正税：E/朝龄漏损从0；公共财富正向加成；有效征收率250..1300‰。
        public const int EffectiveTaxEliteLossMaxPermille = 450;
        public const int EffectiveTaxAgeLossMaxPermille = 250;
        public const int EffectiveTaxWealthBonusStartPermille = 100;
        public const int EffectiveTaxWealthBonusNumerator = 3;
        public const int EffectiveTaxWealthBonusDenominator = 2;
        public const int EffectiveTaxWealthBonusCapPermille = 300;
        public const int EffectiveTaxRateMinPermille = 250;
        public const int EffectiveTaxRateMaxPermille = 1300;
        /// <summary>非黄金物资的国库买入折扣。黄金按1:1入储，鼓励把不可再生金币沉淀到储备。</summary>
        public const float NonGoldTenderRate = 0.60f;
        /// <summary>一条日志打印上限（总日志仍完整记录汇总）。</summary>
        private const int MaxTenderLogs = 12;

        // 累计统计（FiscalDiag / 后续报告）
        public static int CreditsIssued, TenderGrossValue, TenderUnits, TenderGoldUnits, TenderCities;
        /// <summary>交易税从卖家实收实体黄金并转入国库信用：也是经实物背书的信用发行，须计入总发行以便对账。</summary>
        public static int GoldTaxCredits;
        public static int PublicExpensePaid, MaintenancePaid, SalaryPaid, UpkeepPaid, WarPaid;
        // 本年度折价发行情况
        public static int LastIssued, LastTenderGross, LastTenderUnits, LastTenderGoldUnits, LastTenderCities;
        // 王朝周期律（2026-12-26）：E->官俸漏入富城、E->粮税地方截留、新朝清算。
        public static int SalaryEliteLeak, TaxEliteWithheld;
        public static int EliteRevenueEroded, DynastyLevyCapped, DynastyLevyCapSkipped;
        public static int SavingsLevyCollected, SavingsLevyToTreasury, SavingsLevyRebated, SavingsLevyCities;
        public static int StateCostExtraObligated, StateCostMaxMultiplierPermille = 1000;
        public static long StateCostEliteObligated, StateCostAgeObligated, StateCostWealthObligated;
        public static long TaxGrossAssessed, TaxEffectiveAssessed, TaxEliteLoss, TaxAgeLoss, TaxPublicBonus;
        public static int DynastyLevies, DynastyLevyTaken, DynastyLevyToTreasury, DynastyLevyCancelled;
        public static int DynastyFiscalErrors;
        internal const string KeyLastCivilOwner = "ext1_fiscal_last_civ_owner";
        // 2026-12-26 总账验收：全口径账户守恒审计（内存，读档/换世界后首年只立基线）。
        public static int FiscalAuditMismatchYears;
        public static int AuditErrors;
        public static long FiscalAuditLastGap, FiscalAuditLastExpectedDelta, FiscalAuditLastActualDelta;
        // 低层真实发生额：所有城账/居民/国库的Add与Take都经过这里，可识别“合法销毁”与“未入账丢失”。
        internal static long LedgerInflow, LedgerOutflow;
        internal static long TreasuryInflow, TreasuryOutflow, CityCreditInflow, CityCreditOutflow;
        internal static long HouseholdInflow, HouseholdOutflow;
        private static int _auditPrevYear = -1, _auditPrevIssued;
        private static long _auditPrevTotal = -1, _auditPrevRetired, _auditPrevLedgerNet;
        private static long _auditPrevTreasuryNet, _auditPrevCityNet, _auditPrevHouseholdNet;
        private static Dictionary<long, CityCreditAccountSnapshot> _auditPrevCities;
        private static Dictionary<long, TreasuryAccountSnapshot> _auditPrevTreasuries;
        private static readonly Dictionary<long, AnnualKingdomFlow> _annualFlows = new Dictionary<long, AnnualKingdomFlow>();
        private static readonly Dictionary<long, DynastyFiscalSample> _dynastySamples = new Dictionary<long, DynastyFiscalSample>();

        public static void Reset()
        {
            CreditsIssued = TenderGrossValue = TenderUnits = TenderGoldUnits = TenderCities = 0;
            GoldTaxCredits = 0;
            PublicExpensePaid = MaintenancePaid = SalaryPaid = UpkeepPaid = WarPaid = 0;
            LastIssued = LastTenderGross = LastTenderUnits = LastTenderGoldUnits = LastTenderCities = 0;
            SalaryEliteLeak = TaxEliteWithheld = 0;
            EliteRevenueEroded = DynastyLevyCapped = DynastyLevyCapSkipped = 0;
            SavingsLevyCollected = SavingsLevyToTreasury = SavingsLevyRebated = SavingsLevyCities = 0;
        StateCostExtraObligated = 0;
        StateCostEliteObligated = StateCostAgeObligated = StateCostWealthObligated = 0;
        TaxGrossAssessed = TaxEffectiveAssessed = TaxEliteLoss = TaxAgeLoss = TaxPublicBonus = 0;
            StateCostMaxMultiplierPermille = 1000;
            DynastyLevies = DynastyLevyTaken = DynastyLevyToTreasury = DynastyLevyCancelled = 0;
            DynastyFiscalErrors = 0;
            FiscalAuditMismatchYears = 0;
            AuditErrors = 0;
            FiscalAuditLastGap = FiscalAuditLastExpectedDelta = FiscalAuditLastActualDelta = 0;
            _auditPrevYear = -1;
            _auditPrevIssued = 0;
            _auditPrevTotal = -1;
            _auditPrevRetired = 0;
            _auditPrevLedgerNet = 0;
            LedgerInflow = LedgerOutflow = 0;
            TreasuryInflow = TreasuryOutflow = CityCreditInflow = CityCreditOutflow = HouseholdInflow = HouseholdOutflow = 0;
            _auditPrevTreasuryNet = _auditPrevCityNet = _auditPrevHouseholdNet = 0;
            _auditPrevTreasuries = null;
            _auditPrevCities = null;
            _annualFlows.Clear();
            _dynastySamples.Clear();
            FiscalArrearsLedger.Reset();
            _lastDynastySummary = "尚无观察";
            FiscalContinuitySystem.Reset();
        }

        // ═══════════ 账户读写 ═══════════

        internal static void NoteTreasuryInflow(long pAmount) { if (pAmount > 0) { LedgerInflow += pAmount; TreasuryInflow += pAmount; } }
        internal static void NoteTreasuryOutflow(long pAmount) { if (pAmount > 0) { LedgerOutflow += pAmount; TreasuryOutflow += pAmount; } }
        internal static void NoteCityInflow(long pAmount) { if (pAmount > 0) { LedgerInflow += pAmount; CityCreditInflow += pAmount; } }
        internal static void NoteCityOutflow(long pAmount) { if (pAmount > 0) { LedgerOutflow += pAmount; CityCreditOutflow += pAmount; } }
        internal static void NoteHouseholdInflow(long pAmount) { if (pAmount > 0) { LedgerInflow += pAmount; HouseholdInflow += pAmount; } }
        internal static void NoteHouseholdOutflow(long pAmount) { if (pAmount > 0) { LedgerOutflow += pAmount; HouseholdOutflow += pAmount; } }

        public static int GetCityCredit(City pCity)
        {
            if (pCity == null || pCity.data == null) return 0;
            int v = 0;
            try { pCity.data.get(KeyCityCredit, out v, 0); } catch { v = 0; }
            return v < 0 ? 0 : v;
        }

        public static void AddCityCredit(City pCity, int pAmount)
        {
            if (pCity == null || pCity.data == null || pAmount == 0) return;
            int cur = GetCityCredit(pCity);
            int next = cur + pAmount;
            if (next < 0) next = 0;
            try
            {
                pCity.data.set(KeyCityCredit, next);
                if (next >= cur) NoteCityInflow(next - cur); else NoteCityOutflow(cur - next);
            }
            catch { }
        }

        /// <summary>从城账取信用；pKeep 是保留底。返回实际扣除。</summary>
        public static int TakeCityCredit(City pCity, int pAmount, int pKeep)
        {
            if (pCity == null || pCity.data == null || pAmount <= 0) return 0;
            int cur = GetCityCredit(pCity);
            int avail = cur - Math.Max(0, pKeep);
            if (avail <= 0) return 0;
            int take = Math.Min(pAmount, avail);
            try { pCity.data.set(KeyCityCredit, cur - take); NoteCityOutflow(take); } catch { return 0; }
            return take;
        }

        public static int GetHousehold(City pCity)
        {
            if (pCity == null || pCity.data == null) return 0;
            int v = 0;
            try { pCity.data.get(EconomySystem.KeyHousehold, out v, 0); } catch { v = 0; }
            return v < 0 ? 0 : v;
        }

        public static void AddHousehold(City pCity, int pAmount)
        {
            if (pCity == null || pCity.data == null || pAmount == 0) return;
            int cur = GetHousehold(pCity);
            int next = cur + pAmount;
            if (next < 0) next = 0;
            try
            {
                pCity.data.set(EconomySystem.KeyHousehold, next);
                if (next >= cur) NoteHouseholdInflow(next - cur); else NoteHouseholdOutflow(cur - next);
            }
            catch { }
        }

        public static int TakeHousehold(City pCity, int pAmount)
        {
            if (pCity == null || pCity.data == null || pAmount <= 0) return 0;
            int cur = GetHousehold(pCity);
            int take = Math.Min(pAmount, cur);
            if (take <= 0) return 0;
            try { pCity.data.set(EconomySystem.KeyHousehold, cur - take); NoteHouseholdOutflow(take); } catch { return 0; }
            return take;
        }

        // ═══════════ 2026-12-26 王朝周期律：E/H观察与财富反馈 ═══════════

        private static AnnualKingdomFlow FlowOf(Kingdom pKingdom)
        {
            if (pKingdom == null) return null;
            long id;
            try { id = pKingdom.getID(); } catch { return null; }
            AnnualKingdomFlow f;
            if (!_annualFlows.TryGetValue(id, out f))
            {
                f = new AnnualKingdomFlow();
                _annualFlows[id] = f;
            }
            return f;
        }

        /// <summary>私人工资由城账发到居民时也计入该王国年度居民回流，供E的储蓄年数使用。</summary>
        public static void NotePrivateWageIncome(City pCity, int pAmount)
        {
            if (pAmount <= 0 || pCity == null) return;
            try
            {
                AnnualKingdomFlow f = FlowOf(pCity.kingdom);
                if (f != null) f.income += pAmount;
            }
            catch { }
        }

        private static void NotePublicIncome(Kingdom pKingdom, int pAmount)
        {
            if (pKingdom == null || pAmount <= 0) return;
            try
            {
                AnnualKingdomFlow f = FlowOf(pKingdom);
                if (f != null) { f.income += pAmount; f.publicSpent += pAmount; }
            }
            catch { }
        }

        // 王国状态页的年度税册（与DynastyE/H同一次年度结账）：只读计数，不改变征收。
        public static void NoteFoodTax(Kingdom pKingdom, int pAmount)
        {
            if (pKingdom == null || pAmount <= 0) return;
            try { AnnualKingdomFlow f = FlowOf(pKingdom); if (f != null) f.foodTax += pAmount; } catch { }
        }

        public static void NoteLandPollTax(Kingdom pKingdom, int pTaken, int pPollPart)
        {
            if (pKingdom == null || pTaken <= 0) return;
            try
            {
                AnnualKingdomFlow f = FlowOf(pKingdom);
                if (f != null)
                {
                    int poll = Math.Max(0, Math.Min(pTaken, pPollPart));
                    f.pollTax += poll;
                    f.landTax += pTaken - poll;
                }
            }
            catch { }
        }

        public static void NoteTradeTax(Kingdom pKingdom, int pAmount)
        {
            if (pKingdom == null || pAmount <= 0) return;
            try { AnnualKingdomFlow f = FlowOf(pKingdom); if (f != null) f.tradeTax += pAmount; } catch { }
        }

        /// <summary>只记录本年实际应付/实付（欠俸、欠饷、战费、维护共用）；不另扣款。</summary>
        private static void NoteObligation(Kingdom pKingdom, int pWant, int pPaid)
        {
            if (pKingdom == null || pWant <= 0) return;
            try
            {
                AnnualKingdomFlow f = FlowOf(pKingdom);
                if (f == null) return;
                f.obligation += pWant;
                if (pPaid > 0) f.paid += Math.Min(pPaid, pWant);
            }
            catch { }
        }

        /// <summary>按人均居民信用挑最富城；无人口则不能按人均比较，返回null（不反馈）。</summary>
        public static City FindWealthiestByHouseholdPerPerson(List<City> pCities)
        {
            if (pCities == null) return null;
            City best = null;
            long bestHh = 0, bestPop = 1;
            for (int i = 0; i < pCities.Count; i++)
            {
                City c = pCities[i];
                if (c == null || c.data == null) continue;
                int pop = WeightOf(c);
                if (pop <= 0) continue;
                int hh = GetHousehold(c);
                if (best == null || (long)hh * bestPop > bestHh * pop)
                {
                    best = c; bestHh = hh; bestPop = pop;
                }
            }
            return best;
        }

        public static City FindWealthiestCity(Kingdom pKingdom)
        {
            if (pKingdom == null) return null;
            try { return FindWealthiestByHouseholdPerPerson(pKingdom.cities); }
            catch { return null; }
        }

        public static int ElitePressurePermille(Kingdom pKingdom)
        {
            if (pKingdom == null) return 0;
            try
            {
                long id = pKingdom.getID();
                DynastyFiscalSample s;
                return _dynastySamples.TryGetValue(id, out s) ? s.elitePressurePermille : 0;
            }
            catch { return 0; }
        }

        /// <summary>由上一财政年度E计算官俸漏入富城的千分比；半强度上限500‰。</summary>
        public static int SalaryLeakPermille(int pElitePermille)
        {
            if (pElitePermille <= 250) return 0;
            int over = Math.Min(750, pElitePermille - 250);
            return (int)((long)over * 500 / 750);
        }

        /// <summary>E对粮税的截留千分比 T=.45E；E=1000→450‰。</summary>
        public static int TaxWithholdPermille(int pElitePermille)
        {
            if (pElitePermille <= 0) return 0;
            if (pElitePermille > 1000) pElitePermille = 1000;
            return (int)((long)pElitePermille * 450 / 1000);
        }

        /// <summary>E在550以下不收高集中附加成本；550以上线性上升，E=1000时田丁实收让渡400‰。</summary>
        public static int EliteTaxErosionPermille(int pElitePermille)
        {
            if (pElitePermille <= EliteTaxErosionStart) return 0;
            int over = Math.Min(1000, pElitePermille) - EliteTaxErosionStart;
            if (over <= 0) return 0;
            int p = (int)((long)over * EliteTaxErosionMaxPermille / (1000 - EliteTaxErosionStart));
            return p < 0 ? 0 : (p > EliteTaxErosionMaxPermille ? EliteTaxErosionMaxPermille : p);
        }

        /// <summary>
        /// 2026-12-27 数值平衡第四轮：年度城级超额累进积财税。
        /// 现有居民账本只有城级汇总；以本城人口分摊全国年度居民回流作为收入参照，
        /// 6年收入以内不碰；超出6年至16年部分每年10‰，超出16年部分每年25‰。
        /// 只取超额，最高税率远低于100%，不会把居民账户扣成负数。所得50%入国库、50%按人口返还本国有居民城。
        /// 全程走TakeHousehold/AddTreasury/AddHousehold低层流水，不新发信用，守恒审计可覆盖。
        /// </summary>
        public static void CollectExcessSavingsLevy(int pYear)
        {
            if (!DynastyFiscalEnabled) return;
            try
            {
                var ks = World.world != null && World.world.kingdoms != null ? World.world.kingdoms.list : null;
                if (ks == null) return;
                for (int ki = 0; ki < ks.Count; ki++)
                {
                    Kingdom k = ks[ki];
                    if (k == null || k.data == null) continue;
                    bool wild = true; try { wild = k.wild; } catch { wild = true; }
                    if (wild) continue;
                    bool civ = false; try { civ = k.isCiv(); } catch { civ = false; }
                    if (!civ) continue;
                    long kid; try { kid = k.getID(); } catch { continue; }
                    AnnualKingdomFlow flow;
                    if (!_annualFlows.TryGetValue(kid, out flow) || flow == null || flow.income <= 0) continue;
                    List<City> cs = k.cities;
                    if (cs == null || cs.Count == 0) continue;
                    List<City> active = new List<City>();
                    long totalPop = 0;
                    for (int i = 0; i < cs.Count; i++)
                    {
                        City c0 = cs[i];
                        if (c0 == null || c0.data == null) continue;
                        int pop0 = WeightOf(c0);
                        if (pop0 <= 0) continue;
                        active.Add(c0); totalPop += pop0;
                    }
                    if (totalPop <= 0) continue;
                    int takenTotal = 0, taxedCities = 0;
                    for (int i = 0; i < active.Count; i++)
                    {
                        City c = active[i];
                        int pop = WeightOf(c);
                        int hh = GetHousehold(c);
                        if (pop <= 0 || hh <= 0) continue;
                        long annualCity = (long)flow.income * pop / totalPop;
                        if (annualCity <= 0) continue;
                        long buffer = annualCity * SavingsLevyBufferYears;
                        if (hh <= buffer) continue;
                        long highStart = annualCity * SavingsLevyHighYears;
                        long lowBase = Math.Min((long)hh, highStart) - buffer;
                        if (lowBase < 0) lowBase = 0;
                        long highBase = Math.Max(0L, (long)hh - highStart);
                        long tax = (lowBase * SavingsLevyLowPermille + highBase * SavingsLevyHighPermille) / 1000L;
                        if (tax <= 0) continue;
                        if (tax > hh) tax = hh;
                        int got = TakeHousehold(c, (int)tax);
                        if (got <= 0) continue;
                        takenTotal += got; taxedCities++;
                    }
                    if (takenTotal <= 0) continue;
                    // 四舍五入到整数：首轮1信用税款向下取整使50%永远为0，国库几乎未得分。
                    int toTreasury = (int)(((long)takenTotal * SavingsLevyTreasurySharePermille + 500) / 1000);
                    if (toTreasury > takenTotal) toTreasury = takenTotal;
                    int dividend = takenTotal - toTreasury;
                    if (toTreasury > 0) EconomySystem.AddTreasury(k, toTreasury);
                    int rebated = dividend > 0 ? DistributeHouseholds(active, dividend) : 0;
                    if (rebated < dividend)
                    {
                        // 分发不足时余款入国库，绝不蒸发/重发。
                        int rest = dividend - rebated;
                        EconomySystem.AddTreasury(k, rest);
                        toTreasury += rest;
                    }
                    SavingsLevyCollected += takenTotal;
                    SavingsLevyToTreasury += toTreasury;
                    SavingsLevyRebated += rebated;
                    SavingsLevyCities += taxedCities;
                    string kn = "?"; try { kn = k.name ?? "?"; } catch { }
                    ExtLog.Info($"SavingsLevy: {pYear} 年 [{kn}] 超额积财税 {takenTotal}（{taxedCities}城）→国库{toTreasury}+按人口返还{rebated}；只征超{SavingsLevyBufferYears}年收入安全垫的居民储蓄，不新发信用");
                }
            }
            catch (Exception e)
            {
                DynastyFiscalErrors++;
                ExtLog.Warn("SavingsLevy: 超额积财税异常 " + e);
            }
        }

        // ═══════════ 国库实物储备 ═══════════

        public static void AddReserve(Kingdom pKingdom, string pResource, int pAmount)
        {
            if (pKingdom == null || pKingdom.data == null || string.IsNullOrEmpty(pResource) || pAmount <= 0) return;
            string key = KeyReservePrefix + pResource;
            int cur = 0;
            try { pKingdom.data.get(key, out cur, 0); } catch { cur = 0; }
            if (cur < 0) cur = 0;
            try { pKingdom.data.set(key, cur + pAmount); } catch { }
        }

        public static int GetReserve(Kingdom pKingdom, string pResource)
        {
            if (pKingdom == null || pKingdom.data == null || string.IsNullOrEmpty(pResource)) return 0;
            int cur = 0;
            try { pKingdom.data.get(KeyReservePrefix + pResource, out cur, 0); } catch { cur = 0; }
            return cur < 0 ? 0 : cur;
        }

        public static int ReserveTotal(string pResource)
        {
            int sum = 0;
            try
            {
                var ks = World.world.kingdoms.list;
                if (ks == null) return 0;
                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom k = ks[i];
                    if (k == null) continue;
                    sum += GetReserve(k, pResource);
                }
            }
            catch { }
            return sum;
        }

        /// <summary>移出并清零某国某类实物储备；返回移出量。只在政权继承时使用。</summary>
        public static int TakeReserve(Kingdom pKingdom, string pResource)
        {
            if (pKingdom == null || pKingdom.data == null || string.IsNullOrEmpty(pResource)) return 0;
            int cur = GetReserve(pKingdom, pResource);
            if (cur <= 0) return 0;
            try { pKingdom.data.set(KeyReservePrefix + pResource, 0); } catch { return 0; }
            return cur;
        }

        /// <summary>
        /// 全口径实物储备估值：遍历所有王国、所有基准价资源。
        /// 基准值=数量×BasePrice；折后估值=黄金面值+非金基准值×60%，用于FiscalDiag覆盖检查。
        /// </summary>
        public static void ReserveValuationTotal(out int pGrossValue, out int pBidValue)
        {
            pGrossValue = 0; pBidValue = 0;
            double nonGoldGross = 0, goldValue = 0;
            try
            {
                var ks = World.world.kingdoms.list;
                if (ks == null) return;
                string[] goods = EconomySystem.Commodities;
                for (int ki = 0; ki < ks.Count; ki++)
                {
                    Kingdom k = ks[ki];
                    if (k == null) continue;
                    for (int gi = 0; gi < goods.Length; gi++)
                    {
                        string rid = goods[gi];
                        if (string.IsNullOrEmpty(rid) || rid == EconomySystem.R_Gold) continue;
                        int amount = GetReserve(k, rid);
                        if (amount <= 0) continue;
                        int price = 0; try { price = EconomySystem.BasePriceOf(rid); } catch { price = 0; }
                        if (price > 0) nonGoldGross += (double)amount * price;
                    }
                    int g = GetReserve(k, EconomySystem.R_Gold);
                    if (g > 0) goldValue += g;
                }
                pGrossValue = (int)Math.Round(goldValue + nonGoldGross);
                pBidValue = (int)Math.Round(goldValue + nonGoldGross * (double)NonGoldTenderRate);
            }
            catch { }
        }

        /// <summary>市集交易税：已把卖家实体金币移入国库储备，同时国库增记信用；计入发行统计。</summary>
        public static void NoteGoldTaxCredit(int pAmount)
        {
            if (pAmount <= 0) return;
            CreditsIssued += pAmount;
            GoldTaxCredits += pAmount;
        }

        private static int TakeActual(City pCity, string pResource, int pWant)
        {
            if (pCity == null || pWant <= 0) return 0;
            int before = 0, after = 0;
            try { before = pCity.getResourcesAmount(pResource); } catch { before = 0; }
            if (before <= 0) return 0;
            if (pWant > before) pWant = before;
            try { pCity.takeResource(pResource, pWant); } catch { return 0; }
            try { after = pCity.getResourcesAmount(pResource); } catch { after = before; }
            int moved = before - after;
            if (moved < 0) moved = 0;
            if (moved > pWant) moved = pWant;
            return moved;
        }

        // ═══════════ 年度：库存折价入库 ═══════════

        /// <summary>
        /// 在 Economy.Snapshot 之后、调拨/交易之前运行。
        /// 保护线用快照目标 Target（口粮、种子、建材、军需、自适应储备已在内）。
        /// 先收超过目标的实体黄金（1:1信用、入储备）；若城账仍低于软上限，再收其他商品，
        /// 按基准价总值 × NonGoldTenderRate 发行。只收真实移出库存的数量，失败不记账。
        /// </summary>
        public static void TenderWindow(List<City> pCities)
        {
            LastIssued = LastTenderGross = LastTenderUnits = LastTenderGoldUnits = LastTenderCities = 0;
            if (!Enabled || pCities == null) return;
            int logs = 0;
            for (int i = 0; i < pCities.Count; i++)
            {
                City c = pCities[i];
                if (c == null || c.data == null) continue;
                try
                {
                    Kingdom k = null; try { k = c.kingdom; } catch { k = null; }
                    if (k == null) continue;
                    EconomySystem.CityEconomy e = EconomySystem.GetEcon(c);
                    if (e == null) continue;

                    int issuedCity = 0, grossCity = 0, unitsCity = 0, goldCity = 0, nonGoldUnits = 0;
                    int room = CityCreditSoftCap - GetCityCredit(c) - GetHousehold(c);
                    if (room <= 0) continue;

                    // ① 剩余实体黄金 → 1:1 信用；实物留在国库储备，不再放到维护里烧。
                    try
                    {
                        EconomySystem.Balance bg = e.Get(EconomySystem.R_Gold);
                        int goldHave = 0; try { goldHave = c.getResourcesAmount(EconomySystem.R_Gold); } catch { goldHave = 0; }
                        int goldSurplus = goldHave - Math.Max(0, bg.Target);
                        int goldWant = Math.Min(goldSurplus, room);
                        int goldMoved = goldWant > 0 ? TakeActual(c, EconomySystem.R_Gold, goldWant) : 0;
                        if (goldMoved > 0)
                        {
                            AddReserve(k, EconomySystem.R_Gold, goldMoved);
                            AddCityCredit(c, goldMoved);
                            bg.KnownDelta -= goldMoved;
                            try { e.Gold = Math.Max(0, goldHave - goldMoved); } catch { }
                            room -= goldMoved;
                            issuedCity += goldMoved;
                            grossCity += goldMoved;
                            unitsCity += goldMoved;
                            goldCity += goldMoved;
                        }
                    }
                    catch (Exception ge) { ExtLog.Debug("Fiscal.TenderGold: " + ge.Message); }

                    // ② 非黄金商品（所有已有基准价的可入库物资）总额折价。
                    if (room > 0 && NonGoldTenderRate > 0f)
                    {
                        // 最大非金基准总值 G，使 floor(G × rate) ≤ room。
                        int grossCap = (int)Math.Floor(((room + 1.0) / NonGoldTenderRate) - 1e-7);
                        int gross = 0;
                        int creditSoFar = 0;
                        string[] goods = EconomySystem.Commodities;
                        for (int gi = 0; gi < goods.Length && gross < grossCap; gi++)
                        {
                            string rid = goods[gi];
                            if (string.IsNullOrEmpty(rid) || rid == EconomySystem.R_Gold) continue;
                            int price = 0;
                            try { price = EconomySystem.BasePriceOf(rid); } catch { price = 0; }
                            if (price <= 0) continue;

                            int actualStock = 0;
                            try { actualStock = c.getResourcesAmount(rid); } catch { actualStock = 0; }
                            EconomySystem.Balance b = e.Get(rid);
                            int surplus = actualStock - Math.Max(0, b.Target);
                            if (surplus <= 0) continue;
                            int maxByGross = (grossCap - gross) / price;
                            if (maxByGross <= 0) continue;
                            int qty = Math.Min(surplus, maxByGross);
                            if (qty <= 0) continue;
                            int moved = TakeActual(c, rid, qty);
                            if (moved <= 0) continue;

                            AddReserve(k, rid, moved);
                            b.KnownDelta -= moved;
                            gross += moved * price;
                            unitsCity += moved;
                            nonGoldUnits += moved;
                            int newCredit = (int)Math.Floor(gross * (double)NonGoldTenderRate + 1e-9);
                            int delta = newCredit - creditSoFar;
                            if (delta > 0)
                            {
                                AddCityCredit(c, delta);
                                creditSoFar = newCredit;
                                issuedCity += delta;
                            }
                        }
                        grossCity += gross;
                    }

                    if (issuedCity > 0)
                    {
                        CreditsIssued += issuedCity;
                        TenderGrossValue += grossCity;
                        TenderUnits += unitsCity;
                        TenderGoldUnits += goldCity;
                        TenderCities++;
                        LastIssued += issuedCity;
                        LastTenderGross += grossCity;
                        LastTenderUnits += unitsCity;
                        LastTenderGoldUnits += goldCity;
                        LastTenderCities++;
                        if (logs < MaxTenderLogs)
                        {
                            logs++;
                            ExtLog.Info($"Fiscal: [{c.name}] 折价入库 金 {goldCity} + 其他物资 {nonGoldUnits} 件（基准值 {grossCity}）→ 城账信用 +{issuedCity}；实物转入国库储备");
                        }
                    }
                }
                catch (Exception ce) { ExtLog.Debug("Fiscal.Tender: " + ce.Message); }
            }
        }

        // ═══════════ 财政支出：信用回流居民 ═══════════

        private static void RecordExpense(string pPurpose, int pAmount)
        {
            if (pAmount <= 0) return;
            PublicExpensePaid += pAmount;
            if (pPurpose == "维护") MaintenancePaid += pAmount;
            else if (pPurpose == "官俸") SalaryPaid += pAmount;
            else if (pPurpose == "常饷") UpkeepPaid += pAmount;
            else if (pPurpose == "战费") WarPaid += pAmount;
        }

        /// <summary>
        /// 2026-12-29回调：E从0每点+1.5‰封顶1600；朝龄每年+1‰封顶500；
        /// 富裕靡费须上年现金>3×基本应付且朝龄>20，20–100岁线性起效，
        /// P超150‰每点+4‰封顶800再乘年龄资格；相加后总封顶4000‰。无样本E/P按0，年龄失载按0。
        /// </summary>
        public static int RulingCostMultiplierPermille(Kingdom pKingdom)
        {
            int elitePart, agePart, wealthPart;
            return RulingCostMultiplierPermille(pKingdom, out elitePart, out agePart, out wealthPart);
        }

        internal static int RulingCostMultiplierPermille(Kingdom pKingdom,
            out int pElitePart, out int pAgePart, out int pWealthPart)
        {
            pElitePart = pAgePart = pWealthPart = 0;
            if (!DynastyFiscalEnabled || pKingdom == null) return 1000;
            int ageYears = 0;
            try
            {
                int year = Date.getCurrentYear();
                ageYears = Chinese_Name.lineage.DynastyPhaseSystem.CurrentDynastyAgeYears(pKingdom, year);
                if (ageYears < 0) ageYears = 0;
            }
            catch { ageYears = 0; }
            int elitePermille = 0, wealthPermille = 0;
            try
            {
                DynastyFiscalSample prior;
                if (TryGetLatestDynastySample(pKingdom, out prior))
                {
                    int pressure = Math.Max(0, Math.Min(1000, prior.elitePressurePermille));
                    elitePermille = (int)Math.Min((long)RulingCostEliteCapPermille,
                        (long)pressure * RulingCostElitePermilleNumerator / RulingCostElitePermilleDenominator);
                    int publicShare = Math.Max(0, Math.Min(1000, prior.publicWealthSharePermille));
                    // 2026-12-29回调：新国无居民时P可被算成1000‰，旧式直接乘会一建国就吃满160%靡费。
                    // 必须同时满足：朝龄>20并平滑到100岁才全效；上年公共现金>3年基本应付，才确有储备可奢。
                    if (publicShare > RulingCostWealthStartPermille &&
                        prior.annualObligation > 0 &&
                        (long)prior.cash > (long)prior.annualObligation * RulingCostWealthReserveYears)
                    {
                        int ageFactor = 0;
                        if (ageYears > RulingCostWealthAgeStartYears)
                            ageFactor = Math.Min(1000,
                                (ageYears - RulingCostWealthAgeStartYears) * 1000 / RulingCostWealthAgeRampYears);
                        if (ageFactor > 0)
                        {
                            int rawWealth = (int)Math.Min((long)RulingCostWealthCapPermille,
                                (long)(publicShare - RulingCostWealthStartPermille) * RulingCostWealthPermillePerPoint);
                            wealthPermille = (int)((long)rawWealth * ageFactor / 1000);
                        }
                    }
                }
            }
            catch { elitePermille = 0; wealthPermille = 0; }
            int agePermille = 0;
            try
            {
                if (ageYears > 0)
                    agePermille = (int)Math.Min((long)RulingCostAgeCapPermille,
                        (long)ageYears * RulingCostAgePermilleNumerator / RulingCostAgePermilleDenominator);
            }
            catch { agePermille = 0; }
            pElitePart = elitePermille; pAgePart = agePermille; pWealthPart = wealthPermille;
            long result = 1000L + elitePermille + agePermille + wealthPermille;
            if (result > RulingCostTotalCapPermille) result = RulingCostTotalCapPermille;
            return result < 1000L ? 1000 : (int)result;
        }

        internal static int EffectiveTaxRatePermille(Kingdom pKingdom,
            out int pEliteLoss, out int pAgeLoss, out int pPublicBonus)
        {
            pEliteLoss = pAgeLoss = pPublicBonus = 0;
            if (!DynastyFiscalEnabled || pKingdom == null) return 1000;
            int E = 0, P = 0;
            try
            {
                DynastyFiscalSample prior;
                if (TryGetLatestDynastySample(pKingdom, out prior))
                {
                    E = Math.Max(0, Math.Min(1000, prior.elitePressurePermille));
                    P = Math.Max(0, Math.Min(1000, prior.publicWealthSharePermille));
                }
            }
            catch { E = 0; P = 0; }
            pEliteLoss = Math.Min(EffectiveTaxEliteLossMaxPermille, (int)((long)E * EffectiveTaxEliteLossMaxPermille / 1000));
            int age = 0;
            try { age = Chinese_Name.lineage.DynastyPhaseSystem.CurrentDynastyAgeYears(pKingdom, Date.getCurrentYear()); }
            catch { age = 0; }
            if (age > 0) pAgeLoss = Math.Min(EffectiveTaxAgeLossMaxPermille, age);
            if (P > EffectiveTaxWealthBonusStartPermille)
                pPublicBonus = Math.Min(EffectiveTaxWealthBonusCapPermille,
                    (P - EffectiveTaxWealthBonusStartPermille) * EffectiveTaxWealthBonusNumerator / EffectiveTaxWealthBonusDenominator);
            int rate = 1000 + pPublicBonus - pEliteLoss - pAgeLoss;
            if (rate < EffectiveTaxRateMinPermille) rate = EffectiveTaxRateMinPermille;
            if (rate > EffectiveTaxRateMaxPermille) rate = EffectiveTaxRateMaxPermille;
            return rate;
        }

        /// <summary>
        /// 2026-12-29 统一正税口径：所有正税从法定毛额G经同一个有效征收率折成实征额。
        /// E/朝龄损耗从0起，公共财富越高加成越多；低置信只禁阶段反馈，不豁免成本。
        /// 只计算应征额，不移动资金；调用方负责从法定纳税人Take并入账。
        /// </summary>
        public static int EffectiveTaxAmount(Kingdom pKingdom, int pGross)
        {
            if (pGross <= 0 || !DynastyFiscalEnabled) return pGross;
            int leakE, leakA, bonus;
            int rate = EffectiveTaxRatePermille(pKingdom, out leakE, out leakA, out bonus);
            long effective = (long)pGross * rate / 1000;
            if (effective <= 0) return 0;
            if (effective > int.MaxValue) effective = int.MaxValue;
            TaxGrossAssessed += pGross;
            TaxEffectiveAssessed += (int)effective;
            TaxEliteLoss += (long)pGross * leakE / 1000;
            TaxAgeLoss += (long)pGross * leakA / 1000;
            TaxPublicBonus += (long)pGross * bonus / 1000;
            return (int)effective;
        }

        /// <summary>把状态附加统治成本计入原始应付，再交给原支付路径；Returned值包含原始预算。</summary>
        private static int StateLinkedRecurringWant(Kingdom pKingdom, int pBaseWant)
        {
            if (pBaseWant <= 0) return pBaseWant;
            int elitePart, agePart, wealthPart;
            int mult = RulingCostMultiplierPermille(pKingdom, out elitePart, out agePart, out wealthPart);
            if (mult <= 1000) return pBaseWant;
            if (mult > StateCostMaxMultiplierPermille) StateCostMaxMultiplierPermille = mult;
            long total = (long)pBaseWant * mult / 1000;
            if (total < pBaseWant) total = pBaseWant;
            if (total > int.MaxValue) total = int.MaxValue;
            int extra = (int)(total - pBaseWant);
            if (extra > 0)
            {
                StateCostExtraObligated += extra;
                // 归因按原始分项比例摊实际extra；触5000‰封顶时也不会让三项相加超过实际附加义务。
                long rawParts = (long)elitePart + agePart + wealthPart;
                if (rawParts > 0)
                {
                    int eliteExtra = (int)((long)extra * elitePart / rawParts);
                    int ageExtra = (int)((long)extra * agePart / rawParts);
                    StateCostEliteObligated += eliteExtra;
                    StateCostAgeObligated += ageExtra;
                    StateCostWealthObligated += extra - eliteExtra - ageExtra;
                }
            }
            return (int)total;
        }

        /// <summary>一座城应付的公共支出：城账→国库，实收信用全额发给本城居民（工资性回流）。</summary>
        public static int PayPublicExpense(City pCity, Kingdom pKingdom, int pWant, string pPurpose, out int pFromCity, out int pFromTreasury)
        {
            pFromCity = 0; pFromTreasury = 0;
            if (!Enabled || pCity == null || pCity.data == null || pWant <= 0) return 0;
            if (pPurpose == "维护") pWant = StateLinkedRecurringWant(pKingdom, pWant);
            int fromCity = TakeCityCredit(pCity, pWant, 0);
            int remaining = pWant - fromCity;
            int fromTreasury = 0;
            if (remaining > 0 && pKingdom != null)
                try { fromTreasury = EconomySystem.TakeTreasury(pKingdom, remaining); } catch { fromTreasury = 0; }
            int paid = fromCity + fromTreasury;
            pFromCity = fromCity; pFromTreasury = fromTreasury;
            NoteObligation(pKingdom, pWant, paid);
            if (paid > 0)
            {
                AddHousehold(pCity, paid);
                NotePublicIncome(pKingdom, paid);
                RecordExpense(pPurpose, paid);
            }
            return paid;
        }

        private static int WeightOf(City pCity)
        {
            int p = 0;
            try { p = pCity.getPopulationPeople(); } catch { p = 0; }
            return p > 0 ? p : 0;
        }

        /// <summary>按人口权重把整数信用分发到各城居民账户；无人口则等分；尾数给最后一个有人口的城，保证不丢。</summary>
        internal static int DistributeHouseholds(List<City> pRecipients, int pAmount)
        {
            if (pRecipients == null || pRecipients.Count == 0 || pAmount <= 0) return 0;
            int n = pRecipients.Count;
            long totalWeight = 0;
            int[] weights = new int[n];
            for (int i = 0; i < n; i++)
            {
                weights[i] = WeightOf(pRecipients[i]);
                totalWeight += weights[i];
            }
            if (totalWeight <= 0)
            {
                for (int i = 0; i < n; i++) weights[i] = 1;
                totalWeight = n;
            }
            int last = 0;
            for (int i = 0; i < n; i++) if (weights[i] > 0) last = i;
            int left = pAmount, moved = 0;
            for (int i = 0; i <= last && left > 0; i++)
            {
                if (weights[i] <= 0) continue;
                int share = (i == last) ? left : (int)((long)pAmount * weights[i] / totalWeight);
                if (share <= 0) continue;
                if (share > left) share = left;
                AddHousehold(pRecipients[i], share);
                moved += share; left -= share;
            }
            return moved;
        }

        /// <summary>按人口权重把整数信用分发到各城城账；无人口城池可接收。</summary>
        internal static int DistributeCityCredits(List<City> pRecipients, int pAmount)
        {
            if (pRecipients == null || pRecipients.Count == 0 || pAmount <= 0) return 0;
            int n = pRecipients.Count;
            long totalWeight = 0;
            int[] weights = new int[n];
            for (int i = 0; i < n; i++) { weights[i] = WeightOf(pRecipients[i]); totalWeight += weights[i]; }
            if (totalWeight <= 0)
            {
                for (int i = 0; i < n; i++) weights[i] = 1;
                totalWeight = n;
            }
            int last = 0;
            for (int i = 0; i < n; i++) if (weights[i] > 0) last = i;
            int left = pAmount, moved = 0;
            for (int i = 0; i <= last && left > 0; i++)
            {
                if (weights[i] <= 0) continue;
                int share = (i == last) ? left : (int)((long)pAmount * weights[i] / totalWeight);
                if (share <= 0) continue;
                if (share > left) share = left;
                AddCityCredit(pRecipients[i], share);
                moved += share; left -= share;
            }
            return moved;
        }

        /// <summary>
        /// 官俸专用公共支出：城账→国库扣款口径不变，但实付信用按人口分给本国各城居民，
        /// 避免官俸/财政消费只淤积在官署所在的少数都城（2026-12-26 长局返修）。
        /// </summary>
        public static int PaySalaryExpense(City pCity, Kingdom pKingdom, int pWant, out int pFromCity, out int pFromTreasury)
        {
            pFromCity = 0; pFromTreasury = 0;
            if (!Enabled || pCity == null || pCity.data == null || pWant <= 0) return 0;
            pWant = StateLinkedRecurringWant(pKingdom, pWant);
            int fromCity = TakeCityCredit(pCity, pWant, 0);
            int remaining = pWant - fromCity;
            int fromTreasury = 0;
            if (remaining > 0 && pKingdom != null)
                try { fromTreasury = EconomySystem.TakeTreasury(pKingdom, remaining); } catch { fromTreasury = 0; }
            int paid = fromCity + fromTreasury;
            pFromCity = fromCity; pFromTreasury = fromTreasury;
            NoteObligation(pKingdom, pWant, paid);
            if (paid > 0)
            {
                List<City> recipient = new List<City>();
                List<City> kcs = null;
                try { kcs = pKingdom != null ? pKingdom.cities : null; } catch { kcs = null; }
                if (kcs != null)
                    for (int i = 0; i < kcs.Count; i++)
                    {
                        City c = kcs[i];
                        if (c != null && c.data != null) recipient.Add(c);
                    }
                int moved;
                if (recipient.Count == 0) { AddHousehold(pCity, paid); moved = paid; }
                else
                {
                    int leaked = 0;
                    City rich = null;
                    int leakPermille = recipient.Count > 1 ? SalaryLeakPermille(ElitePressurePermille(pKingdom)) : 0;
                    if (leakPermille > 0)
                    {
                        rich = FindWealthiestByHouseholdPerPerson(recipient);
                        if (rich != null) leaked = (int)((long)paid * leakPermille / 1000);
                    }
                    int distributed = DistributeHouseholds(recipient, paid - leaked);
                    moved = distributed + leaked;
                    if (leaked > 0)
                    {
                        AddHousehold(rich, leaked);
                        SalaryEliteLeak += leaked;
                    }
                    if (distributed < paid - leaked)
                    {
                        AddHousehold(pCity, paid - moved);
                        moved = paid;
                    }
                }
                if (moved < paid) { AddHousehold(pCity, paid - moved); moved = paid; }
                RecordExpense("官俸", moved);
                NotePublicIncome(pKingdom, moved);
                return moved;
            }
            return 0;
        }

        /// <summary>
        /// 王国公共支出（军饷/战费等）：国库先付，不足从各城城账按现金额扣（保留 pKeepPerCity），
        /// 国库部分按人口分给本国城居民，城账部分直接发给本城居民。返回实发信用。
        /// 不碰实体粮/金库存，不把已收的税凭空消灭。
        /// </summary>
        public static int PayNationalExpense(Kingdom pKingdom, int pWant, int pKeepPerCity, string pPurpose)
        {
            if (!Enabled || pKingdom == null || pWant <= 0) return 0;
            if (pPurpose == "常饷") pWant = StateLinkedRecurringWant(pKingdom, pWant);
            List<City> cities = null;
            try { cities = pKingdom.cities; } catch { cities = null; }
            List<City> valid = new List<City>();
            if (cities != null)
                for (int i = 0; i < cities.Count; i++)
                {
                    City c = cities[i];
                    if (c != null && c.data != null) valid.Add(c);
                }
            if (valid.Count == 0) return 0;

            int fromTreasury = 0;
            try { fromTreasury = EconomySystem.TakeTreasury(pKingdom, pWant); } catch { fromTreasury = 0; }
            int fromCities = 0;
            int remaining = pWant - fromTreasury;
            if (remaining > 0)
            {
                for (int i = 0; i < valid.Count && remaining > 0; i++)
                {
                    City c = valid[i];
                    int take = TakeCityCredit(c, remaining, Math.Max(0, pKeepPerCity));
                    if (take <= 0) continue;
                    AddHousehold(c, take);
                    fromCities += take;
                    remaining -= take;
                }
            }

            // 国库支出也要回到居民手中：按人口比例分给本国城；无人口则给第一座城。
            if (fromTreasury > 0)
            {
                long totalPop = 0;
                int[] pops = new int[valid.Count];
                for (int i = 0; i < valid.Count; i++)
                {
                    int p = 0; try { p = valid[i].getPopulationPeople(); } catch { p = 0; }
                    if (p < 0) p = 0;
                    pops[i] = p; totalPop += p;
                }
                int left = fromTreasury;
                if (totalPop <= 0)
                {
                    AddHousehold(valid[0], fromTreasury);
                }
                else
                {
                    int lastPositive = 0;
                    for (int i = 0; i < valid.Count; i++) if (pops[i] > 0) lastPositive = i;
                    for (int i = 0; i < valid.Count && left > 0; i++)
                    {
                        int share;
                        if (i == lastPositive) share = left;
                        else share = (int)((long)fromTreasury * pops[i] / totalPop);
                        if (share <= 0) continue;
                        if (share > left) share = left;
                        AddHousehold(valid[i], share);
                        left -= share;
                    }
                    if (left > 0) AddHousehold(valid[lastPositive], left); // 无人口城在最后兜底
                }
            }

            int paid = fromTreasury + fromCities;
            NoteObligation(pKingdom, pWant, paid);
            if (paid > 0)
            {
                NotePublicIncome(pKingdom, paid);
                RecordExpense(pPurpose, paid);
            }
            return paid;
        }

        private static int ClampInt(long pValue, int pMin, int pMax)
        {
            if (pValue < pMin) return pMin;
            if (pValue > pMax) return pMax;
            return (int)pValue;
        }

        private static string _lastDynastySummary = "尚无观察";

        /// <summary>全部现存City对象，不按人口、文明类型或归属过滤；只排除已无数据的对象。</summary>
        private static List<City> CollectLedgerCities()
        {
            var result = new List<City>();
            try
            {
                if (World.world == null || World.world.cities == null) return result;
                foreach (City c in World.world.cities)
                {
                    if (c == null || c.data == null) continue;
                    result.Add(c);
                }
            }
            catch (Exception e)
            {
                AuditErrors++;
                ExtLog.Warn("FiscalAudit: 无法盘点全口径城市账本 " + e.Message);
            }
            return result;
        }

        /// <summary>王国状态页只读：现实全账户总信用及不在活跃人口中的滞留余额。</summary>
        internal static long CurrentWorldLedgerTotal(out int pDormantCities, out int pDormantSavings, out int pDormantCityCredit)
        {
            pDormantCities = pDormantSavings = pDormantCityCredit = 0;
            long total = 0;
            try
            {
                foreach (City c in CollectLedgerCities())
                {
                    int hh = GetHousehold(c), cc = GetCityCredit(c);
                    total += (long)hh + cc;
                    if (WeightOf(c) <= 0 && (hh > 0 || cc > 0))
                    {
                        pDormantCities++;
                        pDormantSavings += hh;
                        pDormantCityCredit += cc;
                    }
                }
                if (World.world != null && World.world.kingdoms != null && World.world.kingdoms.list != null)
                {
                    var ks = World.world.kingdoms.list;
                    for (int i = 0; i < ks.Count; i++)
                        if (ks[i] != null && ks[i].data != null) total += EconomySystem.GetTreasury(ks[i]);
                }
            }
            catch (Exception e)
            {
                AuditErrors++;
                ExtLog.Debug("FiscalAudit.CurrentWorldLedgerTotal: " + e.Message);
            }
            return total;
        }

        /// <summary>
        /// 2026-12-26 实机二次修订：年末全口径余额对账。账户总余额变化应等于低层Add/Take的净发生额；
        /// 外交运输损耗等合法销毁已经被Take计入，不能再误报；真正没经过Take的消失才是缺口。
        /// 任何缺口立刻Warn并列出上年有余额而本年不在档的城市，不能只显示“异常0”。
        /// </summary>
        private static void AuditFiscalInventory(int pYear, long pTotal, List<City> pLedgerCities)
        {
            try
            {
                var current = new Dictionary<long, CityCreditAccountSnapshot>();
                if (pLedgerCities != null)
                {
                    for (int i = 0; i < pLedgerCities.Count; i++)
                    {
                        City c = pLedgerCities[i];
                        if (c == null || c.data == null) continue;
                        long id;
                        try { id = c.getID(); } catch { continue; }
                        var a = new CityCreditAccountSnapshot();
                        a.id = id; a.name = "?";
                        try { a.name = c.name ?? "?"; } catch { }
                        a.household = Math.Max(0, GetHousehold(c));
                        a.cityCredit = Math.Max(0, GetCityCredit(c));
                        current[id] = a;
                    }
                }
                var currentTreasuries = new Dictionary<long, TreasuryAccountSnapshot>();
                long actualTreasury = 0, actualCityCredit = 0, actualHousehold = 0;
                foreach (var cc in current.Values) { actualCityCredit += cc.cityCredit; actualHousehold += cc.household; }
                try
                {
                    var ks = World.world != null && World.world.kingdoms != null ? World.world.kingdoms.list : null;
                    if (ks != null)
                    {
                        for (int i = 0; i < ks.Count; i++)
                        {
                            Kingdom k = ks[i];
                            if (k == null || k.data == null) continue;
                            long kid = 0; try { kid = k.getID(); } catch { continue; }
                            var t = new TreasuryAccountSnapshot();
                            t.id = kid; t.name = "?";
                            try { t.name = k.name ?? "?"; } catch { }
                            t.treasury = Math.Max(0, EconomySystem.GetTreasury(k));
                            currentTreasuries[kid] = t;
                            actualTreasury += t.treasury;
                        }
                    }
                }
                catch { }
                long retired = (long)FiscalContinuitySystem.CityHouseholdWrittenOff +
                               FiscalContinuitySystem.CityCreditWrittenOff +
                               FiscalContinuitySystem.OrphanCreditsLost + DynastyLevyCancelled;
                if (_auditPrevTotal >= 0 && _auditPrevCities != null && _auditPrevTreasuries != null)
                {
                    long actualDelta = pTotal - _auditPrevTotal;
                    long issued = CreditsIssued - _auditPrevIssued;
                    long retiredDelta = retired - _auditPrevRetired;
                    long ledgerNet = LedgerInflow - LedgerOutflow;
                    long expectedDelta = ledgerNet - _auditPrevLedgerNet;
                    FiscalAuditLastGap = expectedDelta - actualDelta;
                    FiscalAuditLastExpectedDelta = expectedDelta;
                    FiscalAuditLastActualDelta = actualDelta;
                    long prevTreasuryActual = 0;
                    foreach (var pt in _auditPrevTreasuries.Values) prevTreasuryActual += pt.treasury;
                    long prevCityActual = 0, prevHHActual = 0;
                    foreach (var pc in _auditPrevCities.Values) { prevCityActual += pc.cityCredit; prevHHActual += pc.household; }
                    long treasuryNow = TreasuryInflow - TreasuryOutflow;
                    long cityNow = CityCreditInflow - CityCreditOutflow;
                    long hhNow = HouseholdInflow - HouseholdOutflow;
                    long eT = treasuryNow - _auditPrevTreasuryNet;
                    long eC = cityNow - _auditPrevCityNet;
                    long eH = hhNow - _auditPrevHouseholdNet;
                    long aT = actualTreasury - prevTreasuryActual;
                    long aC = actualCityCredit - prevCityActual;
                    long aH = actualHousehold - prevHHActual;
                    bool classBad = aT != eT || aC != eC || aH != eH;
                    if (actualDelta != expectedDelta || classBad)
                    {
                        FiscalAuditMismatchYears++;
                        string missing = "";
                        int shown = 0;
                        foreach (var oldT in _auditPrevTreasuries.Values)
                        {
                            if (!currentTreasuries.ContainsKey(oldT.id) && oldT.treasury > 0 && shown++ < 10)
                                missing += " [王国 " + oldT.name + " 国库" + oldT.treasury + "]";
                        }
                        foreach (var old in _auditPrevCities.Values)
                        {
                            if (current.ContainsKey(old.id) || (old.household <= 0 && old.cityCredit <= 0)) continue;
                            if (shown++ < 14) missing += " [" + old.name + " 居民" + old.household + "+城账" + old.cityCredit + "]";
                        }
                        if (missing.Length == 0) missing = "（无上一年的有余额账户不在档，检查同账户被直接改值或写入对象不在盘点集）";
                        ExtLog.Warn($"FiscalAudit: {pYear}年 全口径信用不守恒：上年{_auditPrevTotal}→本年{pTotal} 实际变化{actualDelta}，预期{expectedDelta}（账户Add/Take净变动，本年新发行{issued}，已分类核销{retiredDelta}仅作参考），缺口/多计{FiscalAuditLastGap}；分类实际/预期 国库{aT}/{eT} 城账{aC}/{eC} 居民{aH}/{eH}；上年有余额本年不在档:{missing}");
                    }
                }
                _auditPrevYear = pYear;
                _auditPrevTotal = pTotal;
                _auditPrevIssued = CreditsIssued;
                _auditPrevRetired = retired;
                _auditPrevLedgerNet = LedgerInflow - LedgerOutflow;
                _auditPrevTreasuryNet = TreasuryInflow - TreasuryOutflow;
                _auditPrevCityNet = CityCreditInflow - CityCreditOutflow;
                _auditPrevHouseholdNet = HouseholdInflow - HouseholdOutflow;
                _auditPrevCities = current;
                _auditPrevTreasuries = currentTreasuries;
            }
            catch (Exception e)
            {
                AuditErrors++;
                FiscalAuditMismatchYears++;
                ExtLog.Warn("FiscalAudit: 年度全口径对账执行异常 " + e.Message);
            }
        }

        private static bool IsNormalCivilization(Kingdom pKingdom)
        {
            if (pKingdom == null || pKingdom.data == null) return false;
            try { return !pKingdom.wild && pKingdom.isCiv(); } catch { return false; }
        }

        /// <summary>
        /// 年度财政结束后按正常文明王国采E/H。持账城市即使人口归零或易主到非文明也保留：
        /// 当前正常文明名下的休眠城随本国；离开正常文明的失管城按城市保存的最后责任文明计保守压力。
        /// 只写内存快照和最后责任王国id，不新增发行、不动余额。
        /// </summary>
        private static void CaptureDynastyFiscalSamples(int pYear, List<City> pLedgerCities)
        {
            var groups = new Dictionary<long, List<City>>();
            var kingdomById = new Dictionary<long, Kingdom>();
            var externalCities = new HashSet<City>();
            try
            {
                if (World.world != null && World.world.kingdoms != null && World.world.kingdoms.list != null)
                {
                    var ks = World.world.kingdoms.list;
                    for (int i = 0; i < ks.Count; i++)
                    {
                        Kingdom k = ks[i];
                        if (!IsNormalCivilization(k)) continue;
                        long kid = 0;
                        try { kid = k.getID(); } catch { continue; }
                        kingdomById[kid] = k;
                        groups[kid] = new List<City>();
                    }
                }
            }
            catch (Exception e) { ExtLog.Debug("DynastyFiscal: 初始化文明群组 " + e.Message); }
            if (pLedgerCities != null)
            {
                // 第一遍只把当前仍属正常文明的城归本国，并持久记下最后责任文明。
                for (int i = 0; i < pLedgerCities.Count; i++)
                {
                    City c = pLedgerCities[i];
                    if (c == null || c.data == null) continue;
                    Kingdom k = null;
                    try { k = c.kingdom; } catch { k = null; }
                    if (!IsNormalCivilization(k)) continue;
                    long id = 0;
                    try { id = k.getID(); } catch { continue; }
                    if (!kingdomById.ContainsKey(id)) { kingdomById[id] = k; groups[id] = new List<City>(); }
                    groups[id].Add(c);
                    try { c.data.set(KeyLastCivilOwner, id); } catch { }
                }
                // 第二遍把已离开正常文明的失管城归到最后责任文明；资金/人口仍不被旧国冒领。
                for (int i = 0; i < pLedgerCities.Count; i++)
                {
                    City c = pLedgerCities[i];
                    if (c == null || c.data == null) continue;
                    Kingdom current = null;
                    try { current = c.kingdom; } catch { current = null; }
                    if (IsNormalCivilization(current)) continue;
                    long owner = -1L;
                    try { c.data.get(KeyLastCivilOwner, out owner, -1L); } catch { owner = -1L; }
                    if (owner < 0 || !kingdomById.ContainsKey(owner)) continue;
                    groups[owner].Add(c);
                    externalCities.Add(c);
                }
            }

            int maxE = -1, maxH = -1, maxPublicShare = -1, observed = 0;
            int dormantCitiesObserved = 0, dormantSavingsObserved = 0;
            int externalCitiesObserved = 0, externalSavingsObserved = 0;
            string maxEName = "-", maxHName = "-", maxPublicShareName = "-";
            foreach (var pair in groups)
            {
                Kingdom k = kingdomById[pair.Key];
                List<City> cities = pair.Value;
                try
                {
                    bool wild = true, civ = false;
                    try { wild = k.wild; } catch { wild = true; }
                    try { civ = k.isCiv(); } catch { civ = false; }
                    if (wild || !civ) continue;
                    if (cities.Count == 0) continue;

                    DynastyFiscalSample s = new DynastyFiscalSample();
                    s.year = pYear;
                    int topEffPop = 0, topHh = 0, topId = int.MinValue;
                    int externalCount = 0;
                    for (int i = 0; i < cities.Count; i++)
                    {
                        City c = cities[i];
                        int pop = WeightOf(c);
                        int hh = GetHousehold(c);
                        int cityCredit = GetCityCredit(c);
                        if (externalCities.Contains(c))
                        {
                            // 失管城：不属于本国的资产、人口、可动用城账，仅把余额作为保守E压力。
                            s.household += hh;
                            if (hh > 0 || cityCredit > 0)
                            {
                                externalCount++;
                                s.externalCities++;
                                s.externalSavings += hh;
                                s.externalCityCredit += cityCredit;
                            }
                            if (hh > 0 && (topId == int.MinValue || (long)hh * topEffPop > topHh))
                            {
                                topEffPop = 1; topHh = hh; topId = i;
                            }
                            continue;
                        }
                        s.household += hh;
                        s.population += pop;
                        if (pop > 0)
                        {
                            s.activeCities++;
                            // H的现金覆盖只用可动用的活跃城账；休眠城账仍在总账，但不能拿来充现金。
                            s.cash += cityCredit;
                            if (topId == int.MinValue || (long)hh * topEffPop > (long)topHh * pop)
                            {
                                topEffPop = pop; topHh = hh; topId = i;
                            }
                        }
                        else
                        {
                            if (hh > 0 || cityCredit > 0)
                            {
                                s.dormantCities++;
                                s.dormantSavings += hh;
                                s.dormantCityCredit += cityCredit;
                            }
                            // 仅用于E的保守压力：零人口但有居民余额，视为一个名义持有人，不伪称真实人口。
                            // 这样城市人口/归属消失不能把集中度洗成“财政已恢复”；经营/税/基尼不使用此名义人口。
                            if (hh > 0 && (topId == int.MinValue || (long)hh * topEffPop > (long)topHh))
                            {
                                topEffPop = 1; topHh = hh; topId = i;
                            }
                        }
                    }
        s.cityCount = cities.Count - externalCount;
        s.cash += EconomySystem.GetTreasury(k);
        // 2026-12-29：本国可动用公共现金（活跃城账+国库）÷（公共现金+居民账户）的年末快照。
        // 本年支出/征税只读上一完整年度快照，避免边收边花造成同年度循环。
        long ownWealth = (long)s.cash + Math.Max(0, s.household);
        s.publicWealthSharePermille = ownWealth > 0
            ? ClampInt((long)Math.Max(0, s.cash) * 1000L / ownWealth, 0, 1000) : 0;
        AnnualKingdomFlow flow;
                    if (_annualFlows.TryGetValue(pair.Key, out flow) && flow != null)
                    {
                        s.annualIncome = flow.income;
                        s.annualObligation = flow.obligation;
                        s.annualUnpaid = Math.Max(0, flow.obligation - flow.paid);
                        s.foodTax = Math.Max(0, flow.foodTax);
                        s.landTax = Math.Max(0, flow.landTax);
                        s.pollTax = Math.Max(0, flow.pollTax);
                        s.tradeTax = Math.Max(0, flow.tradeTax);
                        s.taxTotal = s.foodTax + s.landTax + s.pollTax + s.tradeTax;
                        s.publicSpent = Math.Max(0, flow.publicSpent);
                    }
                    s.lowConfidence = s.activeCities <= 1 || s.population <= 0;

                    long rPermille = 0;
                    if (topId != int.MinValue && topEffPop > 0 && topHh > 0 && s.population > 0 && s.household > 0)
                        rPermille = (long)topHh * s.population * 1000L / ((long)topEffPop * s.household);
                    s.rPermille = ClampInt(rPermille, 0, 30000);
                    long rPart = ClampInt(((long)s.rPermille - 1500) * 1000L / 4500L, 0, 1000);

                    long savings = 0;
                    if (s.annualIncome > 0) savings = (long)s.household * 1000L / s.annualIncome;
                    else if (s.household > 0) savings = 24000;
                    s.savingsPermille = ClampInt(savings, 0, 1000000);
                    long sPart = ClampInt(((long)s.savingsPermille - 6000) * 1000L / 18000L, 0, 1000);
                    s.elitePressurePermille = ClampInt((55L * rPart + 45L * sPart + 50L) / 100L, 0, 1000);

                    if (s.annualObligation <= 0)
                    {
                        s.cashCoveragePermille = 1000;
                        s.fiscalDistressPermille = 0;
                    }
                    else
                    {
                        s.cashCoveragePermille = ClampInt((long)s.cash * 1000L / (s.annualObligation * 2L), 0, 1000);
                        long arrearsFull = ClampInt((long)s.annualUnpaid * 4000L / s.annualObligation, 0, 1000);
                // 数值平衡：无欠付时旧权重最高只能到350，永远够不到衰落400。改为45%欠付＋55%现金覆盖不足：
                // 现金充足时只产生温和H；真正低覆盖可单独触发衰落，危机650仍需存在欠付。
                s.fiscalDistressPermille = ClampInt((45L * arrearsFull + 55L * (1000 - s.cashCoveragePermille) + 50L) / 100L, 0, 1000);
                    }

                    FiscalArrearsLedger.ObserveYear(pYear, k, ref s, cities);
                    _dynastySamples[pair.Key] = s;
                    observed++;
                    dormantCitiesObserved += s.dormantCities;
                    dormantSavingsObserved += s.dormantSavings;
                    externalCitiesObserved += s.externalCities;
                    externalSavingsObserved += s.externalSavings;
                    string kname = "?";
                    try { kname = k.name ?? "?"; } catch { }
                    if (s.elitePressurePermille > maxE) { maxE = s.elitePressurePermille; maxEName = kname; }
                    if (s.fiscalDistressPermille > maxH) { maxH = s.fiscalDistressPermille; maxHName = kname; }
                    if (s.publicWealthSharePermille > maxPublicShare) { maxPublicShare = s.publicWealthSharePermille; maxPublicShareName = kname; }
                }
                catch (Exception e)
                {
                    DynastyFiscalErrors++;
                    ExtLog.Warn($"DynastyFiscal: [{pair.Key}] E/H采样异常 {e.Message}");
                }
            }
            FiscalArrearsLedger.AfterSamples(pYear);
            _annualFlows.Clear();
            if (observed > 0)
                _lastDynastySummary = $"观察{observed}国 最高E[{maxEName}]{maxE}‰ 最高H[{maxHName}]{maxH}‰ 最高公共财富占比[{maxPublicShareName}]{maxPublicShare}‰ 休眠城{dormantCitiesObserved}(居民{dormantSavingsObserved}) 失管压力城{externalCitiesObserved}(居民{externalSavingsObserved}) 漏俸累计{SalaryEliteLeak} 积财税{SavingsLevyCollected}(国库{SavingsLevyToTreasury}+返还{SavingsLevyRebated})/{SavingsLevyCities}城 状态附加义务{StateCostExtraObligated}(豪强{StateCostEliteObligated}+朝龄{StateCostAgeObligated}+富裕{StateCostWealthObligated};最高倍率{StateCostMaxMultiplierPermille}‰) 正税毛额{TaxGrossAssessed}(有效应征{TaxEffectiveAssessed}=毛额−E损{TaxEliteLoss}−朝龄损{TaxAgeLoss}+公共财富加成{TaxPublicBonus}−逐笔取整差{TaxGrossAssessed - TaxEffectiveAssessed - TaxEliteLoss - TaxAgeLoss + TaxPublicBonus};当年实入正税{EconomySystem.FoodTax+EconomySystem.LandTax+EconomySystem.PollTax+EconomySystem.TradeTax}) 新朝清算{DynastyLevies}次/{DynastyLevyTaken}(入国库{DynastyLevyToTreasury}+核销{DynastyLevyCancelled}) 新朝封顶{DynastyLevyCapped}次/少抄{DynastyLevyCapSkipped} 采样异常{DynastyFiscalErrors} 欠账国{FiscalArrearsLedger.ActiveDebtors}(累计新增欠付{FiscalArrearsLedger.TotalUnpaidAccumulated}+实际清偿{FiscalArrearsLedger.TotalRepaid};最高债率{FiscalArrearsLedger.MaxDebtRatioPermille}‰/最长连欠{FiscalArrearsLedger.MaxUnpaidStreak}年) 旧账逃兵累计{FiscalArrearsLedger.ArmyDesertersThisYear}(含欠账都尉触发{FiscalArrearsLedger.OfficerCoupTriggersWithArrears})";
            else
                _lastDynastySummary = $"观察0国 休眠城0(居民0) 失管压力城0(居民0) 漏俸累计{SalaryEliteLeak} 积财税{SavingsLevyCollected}(国库{SavingsLevyToTreasury}+返还{SavingsLevyRebated})/{SavingsLevyCities}城 状态附加义务{StateCostExtraObligated}(豪强{StateCostEliteObligated}+朝龄{StateCostAgeObligated}+富裕{StateCostWealthObligated};最高倍率{StateCostMaxMultiplierPermille}‰) 正税毛额{TaxGrossAssessed}(有效应征{TaxEffectiveAssessed}=毛额−E损{TaxEliteLoss}−朝龄损{TaxAgeLoss}+公共财富加成{TaxPublicBonus}−逐笔取整差{TaxGrossAssessed - TaxEffectiveAssessed - TaxEliteLoss - TaxAgeLoss + TaxPublicBonus};当年实入正税{EconomySystem.FoodTax+EconomySystem.LandTax+EconomySystem.PollTax+EconomySystem.TradeTax}) 新朝清算{DynastyLevies}次/{DynastyLevyTaken}(入国库{DynastyLevyToTreasury}+核销{DynastyLevyCancelled}) 新朝封顶{DynastyLevyCapped}次/少抄{DynastyLevyCapSkipped} 采样异常{DynastyFiscalErrors} 欠账国{FiscalArrearsLedger.ActiveDebtors}(累计新增欠付{FiscalArrearsLedger.TotalUnpaidAccumulated}+实际清偿{FiscalArrearsLedger.TotalRepaid};最高债率{FiscalArrearsLedger.MaxDebtRatioPermille}‰/最长连欠{FiscalArrearsLedger.MaxUnpaidStreak}年) 旧账逃兵累计{FiscalArrearsLedger.ArmyDesertersThisYear}(含欠账都尉触发{FiscalArrearsLedger.OfficerCoupTriggersWithArrears})";
        }

        internal static bool TryGetLatestDynastySample(Kingdom pKingdom, out DynastyFiscalSample pSample)
        {
            pSample = default(DynastyFiscalSample);
            if (pKingdom == null) return false;
            try
            {
                long id = pKingdom.getID();
                return _dynastySamples.TryGetValue(id, out pSample);
            }
            catch { return false; }
        }

        /// <summary>
        /// 真正改朝时一次：只清当前人均最富城的超额居民储蓄，保护线为2×各城人均中位数。
        /// 25%–60%按旧朝E千分数计；抄没40%入新朝国库、60%核销，不新发。单城国保护线≥全额→自然清0。
        /// </summary>
        internal static void ApplyNewDynastyLevy(Kingdom pKingdom, int pYear, int pInheritedElitePermille)
        {
            if (!DynastyFiscalEnabled || pKingdom == null || pKingdom.data == null) return;
            try
            {
            // 新朝从自己的财政观察重新起算：旧朝E/H不再作为新朝俸禄/税基的反馈，也不带入下一条阶段观察。
            long kingdomId = pKingdom.getID();
            DynastyFiscalSample priorSample;
            int annualRef = TryGetLatestDynastySample(pKingdom, out priorSample) ? Math.Max(0, priorSample.annualObligation) : 0;
            AnnualKingdomFlow currentFlow;
            if (_annualFlows.TryGetValue(kingdomId, out currentFlow) && currentFlow != null && currentFlow.obligation > annualRef)
                annualRef = currentFlow.obligation;
            _dynastySamples.Remove(kingdomId);
                List<City> cities = new List<City>();
                List<double> ratios = new List<double>();
                City top = null;
                long topHh = 0;
                int topPop = 0;
                double topRatio = -1.0;
                List<City> cs = pKingdom.cities;
                if (cs != null)
                    for (int i = 0; i < cs.Count; i++)
                    {
                        City c = cs[i];
                        if (c == null || c.data == null) continue;
                        int pop = WeightOf(c);
                        if (pop <= 0) continue;
                        int hh = GetHousehold(c);
                        double ratio = hh / (double)pop;
                        cities.Add(c);
                        ratios.Add(ratio);
                        if (ratio > topRatio) { topRatio = ratio; top = c; topHh = hh; topPop = pop; }
                    }
                if (top == null || ratios.Count == 0) return;
                ratios.Sort();
                int mid = ratios.Count / 2;
                double median = ratios.Count % 2 == 1 ? ratios[mid] : (ratios[mid - 1] + ratios[mid]) / 2.0;
                long protectedHH = (long)Math.Floor(2.0 * median * topPop);
                long excess = topHh - protectedHH;
                if (excess <= 0) return;
                int e = Math.Max(0, Math.Min(1000, pInheritedElitePermille));
            int ratePermille = 250 + (int)((long)e * 350 / 1000);
            int want = (int)Math.Min(topHh, excess * ratePermille / 1000L);
            if (want <= 0) return;
            int planned = want;
            int levyCap = annualRef > 0 ? annualRef * LevyAnnualObligationCap : 0;
            bool capApplied = false;
            if (levyCap > 0 && want > levyCap)
            {
                want = levyCap;
                capApplied = true;
            }
            int taken = TakeHousehold(top, want);
            if (taken <= 0) return;
            if (capApplied)
            {
                DynastyLevyCapped++;
                DynastyLevyCapSkipped += planned - taken;
            }
                int toTreasury = (int)((long)taken * 40 / 100);
                int cancelled = taken - toTreasury;
                if (toTreasury > 0) EconomySystem.AddTreasury(pKingdom, toTreasury);
                DynastyLevies++;
                DynastyLevyTaken += taken;
                DynastyLevyToTreasury += toTreasury;
                DynastyLevyCancelled += cancelled;
            string capNote = levyCap > 0 ? $"计划{planned}，单次封顶{levyCap}（{LevyAnnualObligationCap}×年应付{annualRef}）" : $"计划{planned}，无年度参照不封顶";
            ExtLog.Info($"DynastyFinance: {pYear} 年 [{pKingdom.name ?? "?"}] 新朝清算 最富城[{top.name ?? "?"}] 全国人均中位{median:0.##} 保护线HH {protectedHH} 超额{excess} 旧朝E{e}‰ 清算率{ratePermille}‰ 抄没{taken}→国库{toTreasury}+核销{cancelled}；不新发信用；{capNote}");
            }
            catch (Exception e)
            {
                DynastyFiscalErrors++;
                ExtLog.Warn("DynastyFinance: 新朝清算异常 " + e);
            }
        }

        // ═══════════ 年度诊断 ═══════════

        public static void LogAnnual(int pYear, List<City> pCities)
        {
            if (!Enabled) return;
            try
            {
                // 经营城pCities仍只用于人口经营；总账必须覆盖全部持账城，零人口/非文明滞留不能漏。
                List<City> ledgerCities = CollectLedgerCities();
                long cityCredit = 0, household = 0;
                int withCredit = 0, maxHousehold = 0;
                int dormantCityAccounts = 0; long dormantSavings = 0, dormantCityCredit = 0;
                for (int i = 0; i < ledgerCities.Count; i++)
                {
                    City c = ledgerCities[i];
                    if (c == null || c.data == null) continue;
                    int cc = GetCityCredit(c);
                    int hh = GetHousehold(c);
                    cityCredit += cc; household += hh;
                    if (cc > 0) withCredit++;
                    if (hh > maxHousehold) maxHousehold = hh;
                    if (WeightOf(c) <= 0 && (hh > 0 || cc > 0))
                    {
                        dormantCityAccounts++;
                        dormantSavings += hh;
                        dormantCityCredit += cc;
                    }
                }
                long treasury = 0;
                try
                {
                    var ks = World.world.kingdoms.list;
                    if (ks != null)
                        for (int i = 0; i < ks.Count; i++)
                            if (ks[i] != null) treasury += EconomySystem.GetTreasury(ks[i]);
                }
                catch { }
                long total = treasury + cityCredit + household;
                string reserve = $"金 {ReserveTotal(EconomySystem.R_Gold)}/银 {ReserveTotal("silver")}/宝石 {ReserveTotal("gems")}/石 {ReserveTotal("stone")}/木 {ReserveTotal("wood")}";
                int rg, rb; ReserveValuationTotal(out rg, out rb);
                double cov = total > 0 ? rb * 100.0 / total : 0.0;
                double topPct = household > 0 ? maxHousehold * 100.0 / household : 0.0;
                long gap = (long)CreditsIssued - total;
                if (DynastyFiscalEnabled)
                {
                    CaptureDynastyFiscalSamples(pYear, ledgerCities);
                    AuditFiscalInventory(pYear, total, ledgerCities);
                }
                ExtLog.Info($"FiscalDiag: {pYear} 年 —— 财政信用总额 {total}（国库 {treasury} + 城账 {cityCredit} + 居民 {household}；有城账的城 {withCredit}/{ledgerCities.Count}）；账簿城 {ledgerCities.Count}（活跃经营 {pCities.Count}；休眠有余额 {dormantCityAccounts} 城：居民 {dormantSavings}+城账 {dormantCityCredit}）；本年折价发行 {LastIssued}（入库基准值 {LastTenderGross}、实物 {LastTenderUnits} 件，其中金 {LastTenderGoldUnits}；{LastTenderCities} 城）；累计发行 {CreditsIssued}（含交易税金转信用 {GoldTaxCredits}）；累计公共支出回流 {PublicExpensePaid}（维护 {MaintenancePaid}+官俸 {SalaryPaid}+常饷 {UpkeepPaid}+战费 {WarPaid}）；国库实物储备 {reserve}；全口径国储基准值 {rg}/折后估值 {rb}（信用覆盖 {cov:0}%）；居民最大城储蓄 {maxHousehold}（{topPct:0.0}%）；城废钩子 调用 {FiscalContinuitySystem.CityRemoveCalls}/无余额 {FiscalContinuitySystem.CityRemoveZeroBalance}/带余额 {FiscalContinuitySystem.CityRemovePositive}/重复 {FiscalContinuitySystem.CityRemoveRepeated}/空数据 {FiscalContinuitySystem.CityRemoveNullData}/失败 {FiscalContinuitySystem.CityRemoveFailed}/清偿 {FiscalContinuitySystem.CitySettlements}；城废折价清偿 {FiscalContinuitySystem.CitySettlements} 座（当时活人 {FiscalContinuitySystem.CityLivingAtSettlement}/库存基准值 {FiscalContinuitySystem.CityGoodsBaseValueAtSettlement}）→保护疏散 城账 {FiscalContinuitySystem.CityCreditMoved}+居民 {FiscalContinuitySystem.CityHouseholdMoved}，核销 城账 {FiscalContinuitySystem.CityCreditWrittenOff}+居民 {FiscalContinuitySystem.CityHouseholdWrittenOff}；国绝继承 {FiscalContinuitySystem.KingdomSettlements} 国/信用 {FiscalContinuitySystem.KingdomCreditsMoved}/物资 {FiscalContinuitySystem.KingdomReserveUnitsMoved} 件（折后约 {FiscalContinuitySystem.KingdomReserveBidMoved}）；无主损失 {FiscalContinuitySystem.OrphanCreditsLost}；继承钩子 调用 {FiscalContinuitySystem.KingdomRemoveCalls}/过滤 {FiscalContinuitySystem.KingdomRemoveSkipped}/零资产 {FiscalContinuitySystem.KingdomRemoveZeroAsset}/重复 {FiscalContinuitySystem.KingdomRemoveDuplicate}/野国带资产 {FiscalContinuitySystem.KingdomRemoveWildWithAsset}/旧对象再现资产 {FiscalContinuitySystem.KingdomRemoveDuplicateWithAsset}/异常 {FiscalContinuitySystem.Errors}；信用总流量 入{LedgerInflow}/出{LedgerOutflow}/净{LedgerInflow - LedgerOutflow}；全账对账 不符年数 {FiscalAuditMismatchYears}/本年末守恒差 {FiscalAuditLastGap}（预期变动 {FiscalAuditLastExpectedDelta}/实际 {FiscalAuditLastActualDelta}）/审计异常 {AuditErrors}；王朝财政 {_lastDynastySummary}；累计发行−当前余额 {gap}");
            }
            catch (Exception e) { ExtLog.Debug("Fiscal.Diag: " + e.Message); }
        }
    }
}
