using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using ZongFaZhiExt.Cities;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.Farms;
using ZongFaZhiExt.States;

namespace ZongFaZhiExt.Economy
{
    /// <summary>
    /// 需求19：经济系统（v1，2026-12-15）。
    ///
    /// ═══ 用户定的口径 ═══
    ///
    ///   ① 商品（基准价 gold）：
    ///        meat 1 / wheat 1 / fish 1 / bread 2 / wood 1 / stone 1 /
    ///        common_metals 2 / leather 2 / bones 1
    ///       + 经济作物产物/种子（2026-12-17）：gems 10 / crystal_salt 2 / candy 2 / peppers 2 /
    ///         berries 1 / mushrooms 1 / desert_berries 1 / snow_cucumbers 1 / evil_beets 1 / herbs 1
    ///      牲畜价 = 宰杀产肉量 × 6，跟肉价挂钩（见 LivestockSystem.LivestockPrice）
    ///   ② 目标储备（按人口，见 TargetPerCapita）：
    ///        食物合计 = 人口×3（meat 1 + wheat 1 + fish 0.5 + bread 0.5）
    ///        wood/stone = 人口×0.5；common_metals = 人口×0.2；
    ///        leather = 人口×0.2；bones = 人口×0.1；gold = 50（固定）
    ///      自适应：上年出现「原版净消耗」→ 目标上调到 stock + 3×消耗
    ///      （封顶 max(基础×3, 30)）
    ///   ③ 价格浮动：price = 基准 × clamp(1.5 − 0.5×库存/目标, 0.5, 2.0)
    ///   ④ 同国内部调拨（免费）：缺货城 ← 最近的同国盈余城；
    ///      每城每年最多补「缺口的 50%」，源城最多让出「盈余的 50%」
    ///   ⑤ 市场买卖：**有市场（type_market）的城** 用 gold 向有盈余的城买缺货；
    ///      同国优先，其次「关系 ≥ 普通（Ally/Close/Friendly/Neutral）且未交战、
    ///      距离 ≤ 120」的邻国；买家保留 50 gold 底；
    ///      成交价 = 买卖双方价格中点；交易税 10%（计入卖家城金库/贸易额）
    ///   ⑥ 繁荣度 = 覆盖率×80 + 趋势分×20（趋势分 = (平均符号+1)×50），0–100
    ///   ⑦ 本期只做账 + 显示，不接玩法后果；商业城市暂缓
    ///   ⑧ 引种（2026-12-17）：经济作物产物进贸易（同国调拨 + 市场）。
    ///      普通城每年随机 1 种「没在种 且 辖区无对应野生种群」的作物作为引种目标 → 目标储备=起步量（1×1 作物 4 / 3×2 作物 2）；
    ///      商业城不设单一目标（WantsSeed 全放行，尝试所有类型）；无卖方就不买（世界没有的东西不凭空产生）。
    ///      种子/作物产物不进 Tracked（不影响繁荣度）；不做自适应 drawdown。
    ///
    /// ═══ 数据 ═══
    ///
    ///   运行态：_economies（城市 → 各资源 库存/目标/趋势/盈余/缺口 + 繁荣度 + 贸易额）
    ///   持久化（city.data）：ext1_econ_prosperity / ext1_econ_gold /
    ///                          ext1_econ_trade / ext1_econ_tax / ext1_econ_year
    ///   城市详情：本体 CityLivestockPatch 读「金库（实时）」「繁荣度」两行
    ///
    /// ═══ 每年流程（滚年触发，只做一次）═══
    ///
    ///   ① 快照：读库存 → 算 目标 / 盈余 / 缺口 / 趋势 / 繁荣度
    ///   ①b 2026-12-25 全物财政：城把超过储备的实物折价卖给国库 → 城账财政信用（Fiscal.TenderWindow）
    ///   ② 同国调拨（免费，真实搬资源）
    ///   ③ 市场买卖（仍用实体 gold 结算）
    ///   ④ 工资/购粮/税/维护/官俸/军饷全部走财政信用；实体物资只由折价窗口统一入库储备
    ///   ⑤ 写 city.data + 汇总日志 + FiscalDiag
    ///
    ///   首次进入世界（或换世界）：只建基线（快照），下一年才开始调拨/交易。
    /// </summary>
    internal static class EconomySystem
    {
        public static bool Enabled = true;

        // ═══════════ 商品与参数 ═══════════

        public const string R_Gold = "gold";

        /// <summary>
        /// 可交易商品（顺序 = 调拨/买卖优先级：食物/基础先，其后为经济作物产物/种子）。
        /// 2026-12-17：加入 9 种经济作物产物 + crystal_salt（缺种子的城可采购来种）。
        /// </summary>
        public static readonly string[] Commodities =
        {
            "meat", "wheat", "fish", "bread",
            "wood", "stone", "common_metals",
            "leather", "bones",
            // 经济作物产物（种子；按价值降序：宝石最贵）
            "gems", "crystal_salt",
            "candy", "peppers", "berries", "mushrooms",
            "desert_berries", "snow_cucumbers", "evil_beets", "herbs",
            // 2026-12-18 A5：更多物资进贸易（矿产/奢侈品/加工品/杂粮）
            "silver", "mythril", "adamantine", "fertilizer",
            "lemons", "pine_cones", "coconut", "bananas", "honey", "worms",
            "tea", "ale", "cider", "burger", "pie", "sushi", "jam"
        };

        /// <summary>非技能类商品（= Commodities 去掉前 9 项；快照单独更新库存/目标，不进繁荣度）。</summary>
        private static readonly string[] ExtraCommodities =
        {
            "gems", "crystal_salt",
            "candy", "peppers", "berries", "mushrooms",
            "desert_berries", "snow_cucumbers", "evil_beets", "herbs",
            "silver", "mythril", "adamantine", "fertilizer",
            "lemons", "pine_cones", "coconut", "bananas", "honey", "worms",
            "tea", "ale", "cider", "burger", "pie", "sushi", "jam"
        };

        /// <summary>参与繁荣度统计的资源 = 9 基础商品 + gold（经济作物产物不计入，避免扰动既有繁荣度）。</summary>
        private static readonly string[] Tracked =
        {
            "meat", "wheat", "fish", "bread",
            "wood", "stone", "common_metals",
            "leather", "bones", "gold"
        };

        /// <summary>基准价（gold）。</summary>
        private static readonly Dictionary<string, int> BasePrice = new Dictionary<string, int>
        {
            { "meat", 1 }, { "wheat", 1 }, { "fish", 1 }, { "bread", 2 },
            { "wood", 1 }, { "stone", 1 }, { "common_metals", 2 },
            { "leather", 2 }, { "bones", 1 },
            // 经济作物产物/种子（gold/单位）
            { "gems", 10 }, { "crystal_salt", 2 },
            { "candy", 2 }, { "peppers", 2 }, { "berries", 1 }, { "mushrooms", 1 },
            { "desert_berries", 1 }, { "snow_cucumbers", 1 }, { "evil_beets", 1 }, { "herbs", 1 },
            // 2026-12-18 A5：更多物资（矿产/奢侈品/杂粮/加工品；加工品价格=产物基准，用于 B1 利润判定）
            { "silver", 6 }, { "mythril", 12 }, { "adamantine", 15 }, { "fertilizer", 2 },
            { "lemons", 2 }, { "pine_cones", 1 }, { "coconut", 2 }, { "bananas", 2 }, { "honey", 3 }, { "worms", 1 },
            { "tea", 2 }, { "ale", 4 }, { "cider", 4 }, { "burger", 4 }, { "pie", 4 }, { "sushi", 3 }, { "jam", 5 }
        };

        /// <summary>
        /// 固定目标储备（不按人口；2026-12-18 A5 新增商品用）。
        /// 种子类仍走 EconFarmSystem.SeedTargetFor；crystal_salt 走 TargetPerCapita。
        /// </summary>
        private static readonly Dictionary<string, int> FixedTarget = new Dictionary<string, int>
        {
            { "silver", 2 }, { "mythril", 1 }, { "adamantine", 1 }, { "fertilizer", 4 },
            { "lemons", 2 }, { "pine_cones", 2 }, { "coconut", 2 }, { "bananas", 2 }, { "honey", 2 }, { "worms", 1 },
            { "tea", 2 }, { "ale", 1 }, { "cider", 1 }, { "burger", 1 }, { "pie", 1 }, { "sushi", 1 }, { "jam", 1 }
        };

        /// <summary>目标储备 / 人口（食物合计 = 1+1+0.5+0.5 = 3）。</summary>
        private static readonly Dictionary<string, float> TargetPerCapita = new Dictionary<string, float>
        {
            { "meat", 1.0f }, { "wheat", 1.0f }, { "fish", 0.5f }, { "bread", 0.5f },
            { "wood", 0.5f }, { "stone", 0.5f }, { "common_metals", 0.2f },
            { "leather", 0.2f }, { "bones", 0.1f },
            { "crystal_salt", 0.2f }
        };

        /// <summary>金币目标储备（固定）。</summary>
        public const int GoldTarget = 30;   // 2026-12-18：50→30（降交易门槛，让穷城也买得起）
        /// <summary>市场买货时要保留的金库底（不花光）。</summary>
        public const int GoldReserveToKeep = 10;   // 2026-12-18：30→10（原 30 让多数城 spendable<=0 → 不交易）
        /// <summary>交易税：从卖家实收里扣 10% → 入王国国库（kingdom.data: KeyTreasury）；不再只是记账。</summary>
        public const float TaxRate = 0.10f;
        /// <summary>行商加价：无市场/非商业的城参与市场买卖时，成交价 × 此倍率（行商成本；2026-12-18 A4）。</summary>
        public const float PeddlerMarkup = 1.25f;
        // ── 居民端轻量闭环（2026-12-18 A3）──
        /// <summary>每工人年工资（gold；城市 → 居民账户）。</summary>
        public const float WagePerWorker = 0.7f;
        /// <summary>每士兵年工资（gold）。</summary>
        public const float WagePerSoldier = 0.9f;
        /// <summary>人均年购粮量（食物单位；居民按粮价付给城市）。</summary>
        public const float FoodUnitsPerPop = 0.35f;
        /// <summary>发工资时城账信用留底（2026-12-25：10→5；全物财政下20信用/城的本地流动性可真正转动）。</summary>
        public const int HouseholdKeepGold = 5;

        // ── 2026-12-18 财政（税改 + 岁拨回流）──
        /// <summary>粮税：居民粮费里抽 10% 入国库（城代缴，居民照付）。</summary>
        public const float FoodTaxRate = 0.10f;
        /// <summary>田赋/人丁税从城账信用取，保留底40→10（2026-12-25：全物财政下本地流动性目标20，40永不触发）。</summary>
        public const int LandTaxKeepGold = 10;
        /// <summary>国库超过此数的超出部分 → 岁拨按人口回各城。</summary>
        public const int TreasuryRebateFloor = 100;
        public const float TreasuryRebateShare = 0.5f;

        // ── 2026-12-18 二期：运输损耗（同国调拨 + 跨城金转移；按距离）──
        public const float TRANSPORT_BASE = 0.03f;           // 基础损耗 3%
        public const float TRANSPORT_PER_TILE = 0.0008f;     // 每格 +0.08%（10 格 +0.8%）
        public const float TRANSPORT_CAP = 0.30f;            // 上限 30%
        public const float TRANSPORT_ROAD_DISCOUNT = 0.6f;   // 官道贯通 ×0.6
        public const int TRANSPORT_MIN_AMOUNT = 5;           // 少于 5 单位/金 不损耗
        /// <summary>跨国市场买卖最大距离（格）。</summary>
        public const float ForeignTradeRange = 120f;
        /// <summary>同国调拨：每年最多补足缺口的比例。</summary>
        public const float InternalCoverRatio = 0.4f;
        /// <summary>同国调拨：源城每年最多让出盈余的比例。</summary>
        public const float InternalGiveRatio = 0.5f;
        /// <summary>自适应目标储备上限：基础×倍率（不低于 TargetCapMin）。</summary>
        public const int TargetCapFactor = 3;
        public const int TargetCapMin = 30;

        // ── 存档键（city.data）──
        public const string KeyProsperity = "ext1_econ_prosperity";
        public const string KeyGold = "ext1_econ_gold";
        public const string KeyTrade = "ext1_econ_trade";
        public const string KeyTax = "ext1_econ_tax";
        public const string KeyYear = "ext1_econ_year";
        /// <summary>居民端 gold 账户（城市代持；A3 工资/粮费闭环）。</summary>
        public const string KeyHousehold = "ext1_econ_household";
        /// <summary>王国国库（kingdom.data；交易税入、军费出）。</summary>
        public const string KeyTreasury = "ext1_econ_treasury";

        // ── 统计（累计）──
        public static int Transfers, TransferUnits, Trades, TradeGold, TradeTax;
        public static int WagesPaid, FoodSpent, TreasuryIn;
        public static int FoodTax, LandTax, PollTax, Rebates;   // 2026-12-18 财政：粮税 / 田赋 / 人丁税 / 岁拨
        public static int TransportLossUnits, TransportSentUnits;   // 2026-12-18：同国调拨损耗（单位）/ 发出

        // ── 日志预算（每年最多打这么多条明细）──
        private const int MaxLogLines = 24;
        private static int _logLines;

        // ═══════════ 数据结构 ═══════════

        /// <summary>某城某资源的库存/目标/趋势。</summary>
        public sealed class Balance
        {
            public int Stock;
            public int PrevStock;
            public int Target;
            /// <summary>本年度「我方搬运」的净额（+转入 / −转出）。</summary>
            public int KnownDelta;
            /// <summary>库存趋势（剔除我方搬运）：stock − prev − knownDelta。</summary>
            public int Trend;
            public bool HasSnapshot;

            public int Surplus { get { return Stock > Target ? Stock - Target : 0; } }
            public int Deficit { get { return Stock < Target ? Target - Stock : 0; } }

            public float Coverage
            {
                get
                {
                    if (Target <= 0) return 1f;
                    float v = (float)Stock / Target;
                    if (v < 0f) return 0f;
                    if (v > 1f) return 1f;
                    return v;
                }
            }
        }

        /// <summary>一座城市的经济状态。</summary>
        public sealed class CityEconomy
        {
            public long CityId;
            public int Population;
            public int Prosperity;
            public int Gold;
            public int TradeVolume;
            public int TradeTax;
            public int LastYear;
            public readonly Dictionary<string, Balance> Balances = new Dictionary<string, Balance>();

            public CityEconomy(long pId)
            {
                CityId = pId;
                Prosperity = 50;
            }

            public Balance Get(string pId)
            {
                Balance b;
                if (!Balances.TryGetValue(pId, out b))
                {
                    b = new Balance();
                    Balances[pId] = b;
                }
                return b;
            }
        }

        // ═══════════ 运行态 ═══════════

        private static readonly Dictionary<long, CityEconomy> _economies = new Dictionary<long, CityEconomy>();
        private static int _year = int.MinValue;
        private static int _worldSeed = int.MinValue;
        private static object _worldObj;

        // ═══════════ 生命周期 ═══════════

        public static void Reset()
        {
            _economies.Clear();
            FiscalCreditSystem.Reset();
            _year = int.MinValue;
            _worldSeed = int.MinValue;
            _worldObj = null;
            _logLines = 0;
            Transfers = TransferUnits = Trades = TradeGold = TradeTax = 0;
            WagesPaid = FoodSpent = TreasuryIn = 0;
            FoodTax = LandTax = PollTax = Rebates = 0;
            TransportLossUnits = TransportSentUnits = 0;
            _lastGoldTotal = -1;
        }

        /// <summary>每帧：只做世界切换检测（换世界清空运行态）。</summary>
        public static void Tick()
        {
            if (!Enabled) return;

            try
            {
                if (World.world == null || World.world.kingdoms == null) return;

                int seed = 0;
                try { seed = MapBox.current_world_seed_id; } catch { }
                object w = World.world;

                if (seed != _worldSeed || !ReferenceEquals(w, _worldObj))
                {
                    _worldSeed = seed;
                    _worldObj = w;
                    _economies.Clear();
                    _year = int.MinValue;
                    _logLines = 0;
                    _lastGoldTotal = -1;
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Economy.Tick: " + e.Message);
            }
        }

        /// <summary>每年一次：快照 → 同国调拨 → 市场买卖 → 写档 → 汇总日志。</summary>
        public static void AnnualTick()
        {
            if (!Enabled) return;

            try
            {
                if (World.world == null || World.world.kingdoms == null) return;

                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (year == _year) return;
                _year = year;

                List<City> cities = CollectCities();
                if (cities.Count == 0) return;

                bool baseline = _economies.Count == 0;

                // 引种目标（每年滚一次；在快照前定好，目标储备/采购都按它来）
                try { EconFarmSystem.RollSeedWants(cities); } catch { }

                PerfProbe.Run("Economy.Snapshot", () => { Snapshot(cities); }, "Economy.Snapshot: ");
                _logLines = 0;
                // 2026-12-25 全物财政：快照后，城市把超过口粮/种子/生产储备的实物折价向国库结算成城账信用。
                PerfProbe.Run("Fiscal.Tender", () => { FiscalCreditSystem.TenderWindow(cities); }, "Fiscal.Tender: ");

                if (baseline)
                {
                    PerfProbe.Run("Economy.Persist", () => { Persist(cities); }, "Economy.Persist: ");
                    PerfProbe.Run("Economy.Cleanup", () => { Cleanup(cities); }, "Economy.Cleanup: ");
                    ExtLog.Info($"Economy: {year} 年 建立基线（城市 {cities.Count}），下一年开始调拨/交易。");
                    return;
                }

                int t0 = Transfers, tu0 = TransferUnits, tr0 = Trades, tg0 = TradeGold, tx0 = TradeTax;
                int w0 = WagesPaid, f0 = FoodSpent;
                int ft0 = FoodTax, lt0 = LandTax, pt0 = PollTax, rb0 = Rebates, tt0 = TradeTax;
                int wg0 = ZongFaZhiExt.States.MoneyDiplomacySystem.WarCost;
                int wfg0 = ZongFaZhiExt.States.MoneyDiplomacySystem.WarFoodGold;
                int wfu0 = ZongFaZhiExt.States.MoneyDiplomacySystem.WarFoodUnits;
                int tl0 = TransportLossUnits;
                int tlg0 = ZongFaZhiExt.States.MoneyDiplomacySystem.TransferLossGold;

                PerfProbe.Run("Economy.Transfers", () => { InternalTransfers(cities); }, "Economy.Transfers: ");
                PerfProbe.Run("Economy.Market", () => { MarketTrades(cities); }, "Economy.Market: ");
                // 2026-12-18 A3：居民端轻量闭环（工资：城→居民；购粮：居民→城）
                PerfProbe.Run("Economy.Household", () => { HouseholdFlow(cities); }, "Economy.Household: ");
                // 2026-12-25：田赋+人丁税从城账信用取（保留10）→ 国库；国库>100 超出部分 50% 岁拨回城账
                PerfProbe.Run("Economy.TaxRebate", () => { TaxAndRebate(cities, year); }, "Economy.TaxRebate: ");
            // 2026-12-25：建筑/道路年度维护从城账/国库信用支付，实付全额发给本城居民，欠费仍按原规则失修
            PerfProbe.Run("Economy.Maintenance", () => { ZongFaZhiExt.States.MaintenanceSystem.AnnualTick(year); }, "Economy.Maintenance: ");
            // 2026-12-27 数值平衡第四轮：年度居民回流/公共支出结算完后，只对超出安全垫的城级居民储蓄收超额累进积财税。
            PerfProbe.Run("Fiscal.SavingsLevy", () => { FiscalCreditSystem.CollectExcessSavingsLevy(year); }, "Fiscal.SavingsLevy: ");
            PerfProbe.Run("Fiscal.Diag", () => { FiscalCreditSystem.LogAnnual(year, cities); }, "Fiscal.Diag: ");

                PerfProbe.Run("Economy.Persist", () => { Persist(cities); }, "Economy.Persist: ");
                PerfProbe.Run("Economy.Cleanup", () => { Cleanup(cities); }, "Economy.Cleanup: ");

                LogSummary(year, cities, t0, tu0, tr0, tg0, tx0, w0, f0);
                try { DiagEconomy(year, cities, ft0, lt0, pt0, rb0, tt0, wg0, wfg0, wfu0, tl0, tlg0); } catch { }
                try { ZongFaZhiExt.Cities.GoldMineCapSystem.Tick(year); } catch { }
                try { ZongFaZhiExt.Cities.CityBuildingCapSystem.Tick(year); } catch { }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Economy.AnnualTick: " + e.Message);
            }
        }

        public static string Stat()
        {
            return $"调拨 {Transfers} 次/{TransferUnits} 单位，交易 {Trades} 笔/{TradeGold} gold（税入国库 {TreasuryIn}），工资信用 {WagesPaid}，居民粮费信用 {FoodSpent}，粮税 {FoodTax}，田赋+人丁 {LandTax + PollTax}，岁拨 {Rebates}；全物财政发行信用 {FiscalCreditSystem.CreditsIssued}、公共支出回流居民 {FiscalCreditSystem.PublicExpensePaid}";
        }

        // ═══════════ 城市收集 ═══════════

        private static List<City> CollectCities()
        {
            List<City> result = new List<City>();

            try
            {
                if (World.world == null || World.world.kingdoms == null) return result;

                List<Kingdom> ks = World.world.kingdoms.list;
                if (ks == null) return result;

                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom k = ks[i];
                    if (k == null) continue;
                    try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }

                    List<City> cs = k.cities;
                    if (cs == null) continue;

                    for (int j = 0; j < cs.Count; j++)
                    {
                        City c = cs[j];
                        if (c == null) continue;
                        try { if (c.isRekt() || !c.isAlive()) continue; } catch { continue; }

                        int pop = 0;
                        try { pop = c.getPopulationPeople(); } catch { }
                        if (pop <= 0) continue;

                        result.Add(c);
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Economy.CollectCities: " + e.Message);
            }

            return result;
        }

        private static CityEconomy GetOrCreate(City pCity)
        {
            long id = 0;
            try { id = pCity.getID(); } catch { }
            if (id == 0) return null;

            CityEconomy e;
            if (!_economies.TryGetValue(id, out e))
            {
                e = new CityEconomy(id);
                _economies[id] = e;
            }
            return e;
        }

        internal static CityEconomy GetEcon(City pCity)
        {
            if (pCity == null) return null;
            long id = 0;
            try { id = pCity.getID(); } catch { }
            if (id == 0) return null;
            CityEconomy e;
            return _economies.TryGetValue(id, out e) ? e : null;
        }

        private static void Cleanup(List<City> pCities)
        {
            HashSet<long> alive = new HashSet<long>();
            for (int i = 0; i < pCities.Count; i++)
            {
                long id = 0;
                try { id = pCities[i].getID(); } catch { }
                if (id != 0) alive.Add(id);
            }

            List<long> dead = new List<long>();
            foreach (long id in _economies.Keys)
            {
                if (!alive.Contains(id)) dead.Add(id);
            }
            for (int i = 0; i < dead.Count; i++) _economies.Remove(dead[i]);
        }

        // ═══════════ 快照 / 繁荣度 ═══════════

        private static void Snapshot(List<City> pCities)
        {
            int year = _year;

            for (int i = 0; i < pCities.Count; i++)
            {
                City c = pCities[i];
                if (c == null) continue;

                CityEconomy e = GetOrCreate(c);
                if (e == null) continue;

                int pop = 0;
                try { pop = c.getPopulationPeople(); } catch { }
                if (pop < 0) pop = 0;
                e.Population = pop;

                for (int k = 0; k < Tracked.Length; k++)
                {
                    string rid = Tracked[k];
                    Balance b = e.Get(rid);

                    int stock = 0;
                    try { stock = c.getResourcesAmount(rid); } catch { }
                    if (stock < 0) stock = 0;

                    int prev = b.HasSnapshot ? b.Stock : stock;
                    int known = b.HasSnapshot ? b.KnownDelta : 0;
                    int rawTrend = stock - prev;
                    int trend = rawTrend - known;
                    int drawdown = -trend;

                    int baseTarget = BaseTarget(rid, pop);
                    int target = baseTarget;
                    if (drawdown > 0)
                    {
                        int adv = stock + drawdown * 3;
                        if (adv > target) target = adv;
                    }

                    int cap = baseTarget * TargetCapFactor;
                    if (cap < TargetCapMin) cap = TargetCapMin;
                    if (rid == R_Gold) cap = GoldTarget * TargetCapFactor;
                    if (target > cap) target = cap;
                    if (target < 0) target = 0;

                    b.PrevStock = prev;
                    b.Stock = stock;
                    b.Target = target;
                    b.Trend = trend;
                    b.KnownDelta = 0;
                    b.HasSnapshot = true;
                }

                // 经济作物产物/种子：单独更新库存与目标（种子目标来自 EconFarmSystem；crystal_salt 走人口目标）
                // 不进 Tracked / 繁荣度；不做自适应 drawdown（避免"种掉种子"被误判为消耗 → 目标暴涨）
                for (int k = 0; k < ExtraCommodities.Length; k++)
                {
                    string rid2 = ExtraCommodities[k];
                    Balance b2 = e.Get(rid2);

                    int stock2 = 0;
                    try { stock2 = c.getResourcesAmount(rid2); } catch { }
                    if (stock2 < 0) stock2 = 0;

                    int prev2 = b2.HasSnapshot ? b2.Stock : stock2;
                    b2.PrevStock = prev2;
                    b2.Stock = stock2;
                    if (EconFarmSystem.IsSeedProduce(rid2)) b2.Target = EconFarmSystem.SeedTargetFor(c, rid2);
                    else
                    {
                        int ft;
                        if (FixedTarget.TryGetValue(rid2, out ft)) b2.Target = ft;
                        else b2.Target = BaseTarget(rid2, pop);
                    }
                    b2.Trend = 0;
                    b2.KnownDelta = 0;
                    b2.HasSnapshot = true;
                }

                e.Prosperity = ComputeProsperity(e);
                e.TradeVolume = 0;
                e.TradeTax = 0;
                e.LastYear = year;
                e.Gold = 0;
                try { e.Gold = c.getResourcesAmount(R_Gold); } catch { }
            }
        }

        private static int BaseTarget(string pResource, int pPop)
        {
            if (pResource == R_Gold) return GoldTarget;
            if (pPop <= 0) return 0;

            float mult;
            if (!TargetPerCapita.TryGetValue(pResource, out mult)) return 0;

            int v = (int)Math.Round(pPop * (double)mult);
            return v < 0 ? 0 : v;
        }

        private static int ComputeProsperity(CityEconomy pEcon)
        {
            int n = Tracked.Length;
            float coverage = 0f;
            float symbol = 0f;

            for (int i = 0; i < n; i++)
            {
                Balance b = pEcon.Get(Tracked[i]);
                coverage += b.Coverage;
                if (b.Trend > 0) symbol += 1f;
                else if (b.Trend < 0) symbol -= 1f;
            }

            float covScore = coverage / n * 100f;
            float trendScore = (symbol / n + 1f) * 50f;

            float p = covScore * 0.8f + trendScore * 0.2f;
            if (p < 0f) p = 0f;
            if (p > 100f) p = 100f;
            return (int)Math.Round(p);
        }

        // ═══════════ 同国调拨（免费）═══════════

        /// <summary>是否食物类商品（与 TargetPerCapita 的食物四项一致）。</summary>
        private static bool IsFoodResource(string pId)
        {
            switch (pId)
            {
                case "meat": case "wheat": case "fish": case "bread":
                case "berries": case "bananas": case "coconut": case "crystal_salt":
                case "desert_berries": case "evil_beets": case "mushrooms": case "peppers":
                case "herbs": case "candy": case "worms": case "snow_cucumbers":
                case "celestial_avocado": case "pine_cones": case "lemons": case "honey":
                case "tea": case "sushi": case "jam": case "cider": case "ale":
                case "burger": case "pie":
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 同国调拨时某城对某资源的可让出量。
        /// 2026-12-16：据点 的 存粮 是军粮（目标 StrongholdSystem.FOOD_NEED = 60），不 当 余粮 抽走
        ///   （日志实测 1022 条「据点→外」调拨，含 meat/fish/bread，把 据点 军粮 抽低 → 加剧 缺粮）。
        /// </summary>
        private static int DonorAvail(City pCity, Balance pBalance, string pResource)
        {
            int avail = (int)Math.Floor(pBalance.Surplus * (double)InternalGiveRatio);
            if (avail <= 0) return 0;
            if (IsFoodResource(pResource))
            {
                StateKind k = StateKind.Agrarian;
                try { k = StateKindSystem.GetCityKind(pCity); } catch { }
                if (k == StateKind.Stronghold)
                {
                    int foodNow = 0;
                    try { foodNow = pCity.countFoodTotal(); } catch { }
                    int allow = foodNow - StrongholdSystem.FOOD_NEED;
                    if (allow < 0) allow = 0;
                    if (avail > allow) avail = allow;
                }
            }
            return avail;
        }

        private static void InternalTransfers(List<City> pCities)
        {
            // 按王国分组
            Dictionary<long, List<City>> groups = new Dictionary<long, List<City>>();

            for (int i = 0; i < pCities.Count; i++)
            {
                City c = pCities[i];
                if (c == null) continue;

                Kingdom k = null;
                try { k = c.kingdom; } catch { }
                if (k == null) continue;

                long kid = 0;
                try { kid = k.getID(); } catch { }
                if (kid == 0) continue;

                List<City> list;
                if (!groups.TryGetValue(kid, out list))
                {
                    list = new List<City>();
                    groups[kid] = list;
                }
                list.Add(c);
            }

            foreach (KeyValuePair<long, List<City>> kv in groups)
            {
                List<City> list = kv.Value;
                if (list == null || list.Count < 2) continue;

                for (int ri = 0; ri < Commodities.Length; ri++)
                {
                    string rid = Commodities[ri];

                    // 每城本年「可接受调拨」的预算 = 缺口的 50%（救急，剩下的留给市场）
                    int[] budget = new int[list.Count];
                    bool any = false;
                    for (int i = 0; i < list.Count; i++)
                    {
                        CityEconomy e = GetEcon(list[i]);
                        if (e == null) continue;
                        // 种子/作物产物：只有"引种目标城"（商业城=全部）才接收
                        if (EconFarmSystem.IsSeedProduce(rid) && !EconFarmSystem.WantsSeed(list[i], rid)) continue;
                        int def = e.Get(rid).Deficit;
                        if (def <= 0) continue;
                        budget[i] = (int)Math.Ceiling(def * (double)InternalCoverRatio);
                        if (budget[i] < 0) budget[i] = 0;
                        if (budget[i] > 0) any = true;
                    }
                    if (!any) continue;

                    int guard = 0;
                    while (guard++ < 200)
                    {
                        // 选「还有预算且缺口最大」的城
                        int defIdx = -1;
                        int bestDef = 0;
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (budget[i] <= 0) continue;
                            CityEconomy e = GetEcon(list[i]);
                            if (e == null) continue;
                            int def = e.Get(rid).Deficit;
                            if (def <= 0) continue;
                            if (def > bestDef) { bestDef = def; defIdx = i; }
                        }
                        if (defIdx < 0) break;

                        City defCity = list[defIdx];
                        CityEconomy defEcon = GetEcon(defCity);
                        if (defEcon == null) break;
                        Balance defB = defEcon.Get(rid);

                        int want = budget[defIdx];
                        if (want > defB.Deficit) want = defB.Deficit;
                        if (want <= 0) { budget[defIdx] = 0; continue; }

                        // 找最近的、有盈余可让的同国城
                        int srcIdx = -1;
                        float bestDist = float.MaxValue;
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (i == defIdx) continue;
                            City c = list[i];
                            if (c == null) continue;
                            CityEconomy e = GetEcon(c);
                            if (e == null) continue;
                            Balance b = e.Get(rid);
                            int avail = DonorAvail(c, b, rid);
                            if (avail <= 0) continue;

                            float d = Dist(defCity, c);
                            if (d < bestDist) { bestDist = d; srcIdx = i; }
                        }
                        if (srcIdx < 0) break;

                        City srcCity = list[srcIdx];
                        CityEconomy srcEcon = GetEcon(srcCity);
                        if (srcEcon == null) break;
                        Balance srcB = srcEcon.Get(rid);
                        int srcAvail = DonorAvail(srcCity, srcB, rid);
                        int amount = Math.Min(want, srcAvail);
                        if (amount <= 0) break;

                        // 2026-12-18 二期：运输损耗（按距离；官道贯通 ×0.6；loss = ceil(amount × rate)；<5 不损）
                        int loss = 0;
                        try
                        {
                            if (amount >= TRANSPORT_MIN_AMOUNT)
                                loss = (int)Math.Ceiling(amount * (double)TransportRate(srcCity, defCity));
                            if (loss >= amount) loss = amount - 1;
                            if (loss < 0) loss = 0;
                        }
                        catch { loss = 0; }
                        int delivered = amount - loss;

                        int moved = MoveResource(srcCity, defCity, rid, delivered);
                        if (moved <= 0) break;

                        int sent = moved + loss;   // 发出 = 实送 + 途中损耗（损耗凭空消失）
                        srcB.Stock -= sent;
                        srcB.KnownDelta -= sent;
                        defB.Stock += moved;
                        defB.KnownDelta += moved;
                        TransportLossUnits += loss;
                        TransportSentUnits += sent;

                        budget[defIdx] -= moved;
                        if (budget[defIdx] < 0) budget[defIdx] = 0;

                        Transfers++;
                        TransferUnits += moved;

                        LogDetail($"Economy: [{srcCity.name}] → [{defCity.name}] 同国调拨 {rid} {moved}（发出 {sent}，途中损耗 {loss}）");
                        if (moved >= 50 && IsFoodResource(rid))
                        {
                            try { ZongFaZhiExt.Chronicle.Ext1Chronicle.ReliefGrain(srcCity.kingdom, srcCity.name, defCity.name, moved); } catch { }
                        }
                    }
                }
            }
        }

        // ═══════════ 市场买卖（gold）═══════════

        private static void MarketTrades(List<City> pCities)
        {
            for (int i = 0; i < pCities.Count; i++)
            {
                City buyer = pCities[i];
                if (buyer == null) continue;
                // 需求20：商业城市无需市场建筑也可参与市场买卖
                // 2026-12-17：有「引种目标」的普通城也可派商人买种子
                // 2026-12-18 A4：所有城都可参与市场买卖（无市场/非商业 → 行商加价 PeddlerMarkup）
                bool buyerMarket = HasMarket(buyer) || IsCommercial(buyer);

                CityEconomy be = GetEcon(buyer);
                if (be == null) continue;

                for (int ri = 0; ri < Commodities.Length; ri++)
                {
                    string rid = Commodities[ri];

                    Balance bb = be.Get(rid);
                    // 种子/作物产物：只买本城引种目标（商业城=全部）；没目标就不买
                    if (EconFarmSystem.IsSeedProduce(rid) && !EconFarmSystem.WantsSeed(buyer, rid)) continue;
                    if (bb.Deficit <= 0) continue;

                    bool foreign;
                    City seller = FindSeller(pCities, buyer, rid, out foreign);
                    if (seller == null) continue;

                    CityEconomy se = GetEcon(seller);
                    if (se == null) continue;
                    Balance sb = se.Get(rid);
                    if (sb.Surplus <= 0) continue;

                    int unit = TradeUnitPrice(buyer, seller, rid);
                    if (!buyerMarket) unit = (int)Math.Ceiling(unit * (double)PeddlerMarkup);   // A4：行商加价
                    if (unit < 1) unit = 1;

                    int gold = 0;
                    try { gold = buyer.getResourcesAmount(R_Gold); } catch { }
                    int spendable = gold - GoldReserveToKeep;
                    if (spendable <= 0) continue;
                    int maxAfford = spendable / unit;
                    if (maxAfford <= 0) continue;

                    int qty = Math.Min(bb.Deficit, Math.Min(sb.Surplus, maxAfford));
                    if (qty <= 0) continue;

                    int moved = MoveResource(seller, buyer, rid, qty);
                    if (moved <= 0) continue;

                    int total = moved * unit;
                    int paid = MoveResource(buyer, seller, R_Gold, total);

                    if (paid < total)
                    {
                        // 少付（金库不足 / 入仓失败）：按未付部分退货
                        int backQty = (total - paid) / unit;
                        if (backQty > moved) backQty = moved;
                        if (backQty > 0)
                        {
                            int back = MoveResource(buyer, seller, rid, backQty);
                            moved -= back;
                        }
                        if (moved <= 0)
                        {
                            if (paid > 0) MoveResource(seller, buyer, R_Gold, paid);
                            continue;
                        }
                        total = moved * unit;
                    }

                    // 2026-12-18 A2：税真收 —— 从卖家实收里扣 10% → 入卖家所在王国国库（不再只是记账）
                    int tax = 0;
                    if (paid > 0 && TaxRate > 0f)
                    {
                        int wantTax = (int)Math.Round(paid * (double)TaxRate, MidpointRounding.AwayFromZero);   // 2026-12-18：floor→round（小额成交也能收到 1 税）
                        Kingdom taxKingdom = null;
                        try { taxKingdom = seller.kingdom; } catch { taxKingdom = null; }
                        // 2026-12-29：交易税也走统一有效征收率；毛额只做统计，实际只向卖家收净额。
                        wantTax = FiscalCreditSystem.EffectiveTaxAmount(taxKingdom, wantTax);
                        if (wantTax > 0)
                        {
                            int sellerGold = 0;
                            try { sellerGold = seller.getResourcesAmount(R_Gold); } catch { }
                            int collect = Math.Min(wantTax, sellerGold);
                            if (collect > 0)
                            {
                                try { seller.takeResource(R_Gold, collect); } catch { collect = 0; }
                            }
                            if (collect > 0)
                            {
                                Kingdom sk = taxKingdom;
                                AddTreasury(sk, collect);
                                // 卖家实体金币被收集入国库储备；信用入账有对应实物背书。
                                FiscalCreditSystem.AddReserve(sk, R_Gold, collect);
                                FiscalCreditSystem.NoteGoldTaxCredit(collect);
                                FiscalCreditSystem.NoteTradeTax(sk, collect);
                                tax = collect;
                            }
                        }
                    }

                    // 更新余额（把这次搬运记为 KnownDelta，避免次年误判为消耗/增长）
                    sb.Stock -= moved;
                    sb.KnownDelta -= moved;
                    bb.Stock += moved;
                    bb.KnownDelta += moved;

                    Balance bGold = be.Get(R_Gold);
                    Balance sGold = se.Get(R_Gold);
                    bGold.Stock -= paid;
                    bGold.KnownDelta -= paid;
                    sGold.Stock += paid;
                    sGold.KnownDelta += paid;
                    if (tax > 0)
                    {
                        // 税从卖家实收里扣走（入国库）→ 卖家 gold 实际到账 = paid − tax
                        sGold.Stock -= tax;
                        sGold.KnownDelta -= tax;
                    }

                    Trades++;
                    TradeGold += paid;
                    TradeTax += tax;

                    be.TradeVolume += paid;
                    se.TradeVolume += paid;
                    se.TradeTax += tax;

                    LogDetail($"Economy: [{buyer.name}] ← [{seller.name}] 买 {rid} {moved}，付 {paid} gold（税 {tax} 入国库；{(foreign ? "跨国" : "同国")}{(buyerMarket ? "" : "；行商")}）");
                }
            }
        }

        // ═══════════ 居民端轻量闭环（A3，2026-12-18）═══════════
        //
        //   没有居民个人账户（WorldBox actor 不持金）→ 用「城级家计账户」代持（city.data: KeyHousehold）：
        //     2026-12-25 全物财政：这里的收支全部是抽象财政信用，不再从仓库扣实体黄金。
        //     ① 工资：城账信用 → 居民信用账户（士兵/工人同一口径；城账留底 HouseholdKeepGold）
        //     ② 购粮：居民信用按粮价付回城账；粮税从城账转国库信用。
        //     信用只在工资/消费/税收/财政支出间转移；实体库存由 Fiscal.TenderWindow 统一折价入库。
        //     不在本模块改原版营养/吃粮逻辑（营养条照旧），这里只做财政信用结算 + 需求侧价格信号。
        private static void HouseholdFlow(List<City> pCities)
        {
            for (int i = 0; i < pCities.Count; i++)
            {
                City c = pCities[i];
                if (c == null || c.data == null) continue;

                try
                {
                    int pop = 0, war = 0;
                    try { pop = c.getPopulationPeople(); } catch { }
                    try { war = c.countWarriors(); } catch { }
                    if (pop <= 0) continue;
                    if (war < 0) war = 0;
                    if (war > pop) war = pop;
                    int workers = pop - war;

                    int hh = 0;
                    hh = FiscalCreditSystem.GetHousehold(c);

                    int wageMoved = 0;

                    // ① 工资：城账信用 → 居民信用（不是实体金币）
                    int wageWanted = (int)Math.Round(workers * (double)WagePerWorker + war * (double)WagePerSoldier);
                    if (wageWanted > 0)
                    {
                        int wage = FiscalCreditSystem.TakeCityCredit(c, wageWanted, HouseholdKeepGold);
                        if (wage > 0)
                        {
                            // 验收首轮发现：此前只加到局部变量、漏写居民账户，工资会从城账扣掉后消失。
                            // 必须立即落到持久化的居民信用账户，居民随后才能真实用这笔工资购粮。
                            FiscalCreditSystem.AddHousehold(c, wage);
                            FiscalCreditSystem.NotePrivateWageIncome(c, wage);
                            hh += wage; WagesPaid += wage; wageMoved += wage;
                        }
                    }

                    // ② 居民购粮：居民信用 → 城账；再交粮税入国库信用
                    int pWheat = CurrentPrice(c, "wheat");
                    int pMeat = CurrentPrice(c, "meat");
                    int pFish = CurrentPrice(c, "fish");
                    int pBread = CurrentPrice(c, "bread");
                    int avgPrice = (pWheat + pMeat + pFish + pBread + 2) / 4;
                    if (avgPrice < 1) avgPrice = 1;

                    int foodStock = 0;
                    try { foodStock = c.countFoodTotal(); } catch { foodStock = 0; }
                    int units = (int)Math.Ceiling(pop * (double)FoodUnitsPerPop);
                    if (units > foodStock) units = foodStock;         // 没粮就不买（饥荒时自然欠费）
                    int spend = units * avgPrice;

                    int paid = Math.Min(spend, hh);
                    if (paid > 0)
                    {
                        int taken = FiscalCreditSystem.TakeHousehold(c, paid);
                        if (taken > 0)
                        {
                            hh -= taken; FoodSpent += taken;
                            FiscalCreditSystem.AddCityCredit(c, taken);
                            // 粮税 10%：从刚收到的城账信用转入国库信用（不发新钱）。
                            try
                            {
                                int ft = (int)Math.Round(taken * (double)FoodTaxRate, MidpointRounding.AwayFromZero);
                                if (ft > 0)
                                {
                                    Kingdom fk = null; try { fk = c.kingdom; } catch { fk = null; }
                                    // 2026-12-29：粮税不再走旧的多层E截留/侵蚀，统一按有效征收率只实扣净额入国库。
                                    int actually = FiscalCreditSystem.EffectiveTaxAmount(fk, ft);
                                    if (actually > 0)
                                    {
                                        int collected = FiscalCreditSystem.TakeCityCredit(c, actually, 0);
                                        if (collected > 0)
                                        {
                                            if (fk != null) { try { AddTreasury(fk, collected); } catch { } }
                                            FoodTax += collected;
                                            FiscalCreditSystem.NoteFoodTax(fk, collected);
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                    }

                    // 城账/居民账户已经由 FiscalCreditSystem 的增减函数写回；实体库存没动，KnownDelta不用再改。
                }
                catch { }
            }
        }

        private static bool HasMarket(City pCity)
        {
            try { return pCity.hasBuildingType("type_market", true, null); }
            catch { return false; }
        }

        private static bool IsCommercial(City pCity)
        {
            try { return StateKindSystem.GetCityKind(pCity) == StateKind.Commercial; }
            catch { return false; }
        }

        private static City FindSeller(List<City> pCities, City pBuyer, string pResource, out bool pForeign)
        {
            pForeign = false;

            Kingdom bk = null;
            try { bk = pBuyer.kingdom; } catch { }

            City best = null;
            float bestDist = float.MaxValue;

            // ① 同国优先（不限距离）
            for (int i = 0; i < pCities.Count; i++)
            {
                City c = pCities[i];
                if (c == null || c == pBuyer) continue;

                CityEconomy e = GetEcon(c);
                if (e == null || e.Get(pResource).Surplus <= 0) continue;

                Kingdom k = null;
                try { k = c.kingdom; } catch { }
                if (!ReferenceEquals(k, bk)) continue;

                float d = Dist(pBuyer, c);
                if (d < bestDist) { bestDist = d; best = c; }
            }
            if (best != null) return best;

            // ② 跨国：关系 ≥ 普通、未交战、距离 ≤ ForeignTradeRange
            for (int i = 0; i < pCities.Count; i++)
            {
                City c = pCities[i];
                if (c == null || c == pBuyer) continue;

                CityEconomy e = GetEcon(c);
                if (e == null || e.Get(pResource).Surplus <= 0) continue;

                Kingdom k = null;
                try { k = c.kingdom; } catch { }
                if (k == null || ReferenceEquals(k, bk)) continue;

                if (!CanForeignTrade(bk, k)) continue;

                float d = Dist(pBuyer, c);
                if (d > ForeignTradeRange) continue;
                if (d < bestDist) { bestDist = d; best = c; }
            }

            if (best != null) pForeign = true;
            return best;
        }

        private static bool CanForeignTrade(Kingdom pA, Kingdom pB)
        {
            if (pA == null || pB == null || ReferenceEquals(pA, pB)) return false;

            try
            {
                if (pA.isInWarWith(pB)) return false;

                RelationState st = OpinionSystem.GetState(pA, pB);
                return st == RelationState.Ally || st == RelationState.Close
                    || st == RelationState.Friendly || st == RelationState.Neutral;
            }
            catch { return false; }
        }

        /// <summary>
        /// 某城某资源的当前价格（gold/单位；基准 × 库存/目标 浮动，取整 ≥1）。
        /// 2026-12-18：供经济田利润排序（A1）、引种回本判定（A1）、配方利润（B1）用。
        /// </summary>
        public static int CurrentPrice(City pCity, string pResource)
        {
            int basePrice;
            if (!BasePrice.TryGetValue(pResource, out basePrice)) return 0;
            float m = PriceMultiplier(pCity, pResource);
            int v = (int)Math.Round(basePrice * (double)m);
            return v < 1 ? 1 : v;
        }

        /// <summary>基准价（未乘供需系数）。</summary>
        public static int BasePriceOf(string pResource)
        {
            int b;
            return BasePrice.TryGetValue(pResource, out b) ? b : 0;
        }

        // ═══════════ 王国国库（交易税入 / 军费出）═══════════

        public static int GetTreasury(Kingdom pKingdom)
        {
            int v = 0;
            try { if (pKingdom != null && pKingdom.data != null) pKingdom.data.get(KeyTreasury, out v, 0); }
            catch { v = 0; }
            return v < 0 ? 0 : v;
        }

        public static void AddTreasury(Kingdom pKingdom, int pAmount)
        {
            if (pKingdom == null || pAmount <= 0) return;
            try
            {
                int v = GetTreasury(pKingdom);
                pKingdom.data.set(KeyTreasury, v + pAmount);
                TreasuryIn += pAmount;
                FiscalCreditSystem.NoteTreasuryInflow(pAmount);
            }
            catch { }
        }

        /// <summary>从王国国库取钱（军费等），返回实际取到数。</summary>
        public static int TakeTreasury(Kingdom pKingdom, int pAmount)
        {
            if (pKingdom == null || pAmount <= 0) return 0;
            try
            {
                int v = GetTreasury(pKingdom);
                int take = Math.Min(v, pAmount);
                if (take > 0)
                {
                    pKingdom.data.set(KeyTreasury, v - take);
                    FiscalCreditSystem.NoteTreasuryOutflow(take);
                }
                return take;
            }
            catch { return 0; }
        }

        /// <summary>某城某商品的当前价格（按 库存/目标 供需浮动）。</summary>
        public static float PriceMultiplier(City pCity, string pResource)
        {
            CityEconomy e = GetEcon(pCity);
            float ratio = 1f;
            if (e != null)
            {
                Balance b = e.Get(pResource);
                if (b.Target > 0) ratio = (float)b.Stock / b.Target;
            }

            float m = 1.5f - 0.5f * ratio;
            if (m < 0.5f) m = 0.5f;
            if (m > 2.0f) m = 2.0f;
            return m;
        }

        /// <summary>成交价 = 买卖双方价格的中点（向上取整到 1 gold 起）。</summary>
        private static int TradeUnitPrice(City pBuyer, City pSeller, string pResource)
        {
            int basePrice;
            if (!BasePrice.TryGetValue(pResource, out basePrice)) return 0;

            float pb = PriceMultiplier(pBuyer, pResource);
            float ps = PriceMultiplier(pSeller, pResource);
            float mid = (pb + ps) * 0.5f;

            int p = (int)Math.Round(basePrice * (double)mid);
            return p < 1 ? 1 : p;
        }

        // ═══════════ 资源搬运工具 ═══════════

        /// <summary>
        /// 把 pAmount 个资源从 pFrom 真实搬到 pTo。
        /// 返回「实际到账」的数量（可能因库存不足/仓库满而少于 pAmount）。
        /// 若 pTo 入仓不满，余量退回 pFrom。
        /// </summary>
        private static int MoveResource(City pFrom, City pTo, string pResource, int pAmount)
        {
            if (pFrom == null || pTo == null || pFrom == pTo) return 0;
            if (pAmount <= 0 || string.IsNullOrEmpty(pResource)) return 0;

            try
            {
                int before = pFrom.getResourcesAmount(pResource);
                if (before <= 0) return 0;
                if (pAmount > before) pAmount = before;

                pFrom.takeResource(pResource, pAmount);
                int after = pFrom.getResourcesAmount(pResource);
                int removed = before - after;
                if (removed <= 0) return 0;

                int added = 0;
                try { added = pTo.addResourcesToRandomStockpile(pResource, removed); } catch { added = 0; }
                if (added < 0) added = 0;
                if (added > removed) added = removed;

                if (added < removed)
                {
                    // 送不进去的退回源城，避免资源凭空消失
                    try { pFrom.addResourcesToRandomStockpile(pResource, removed - added); } catch { }
                }

                return added;
            }
            catch (Exception e)
            {
                ExtLog.Debug("Economy.MoveResource: " + e.Message);
                return 0;
            }
        }

        internal static float Dist(City pA, City pB)
        {
            try
            {
                return Vector2.Distance(pA.city_center, pB.city_center);
            }
            catch { return float.MaxValue; }
        }

        // ═══════════ 写档 / 日志 ═══════════

        // ═══════════ 2026-12-18 运输损耗 ═══════════

        internal static float TransportRateForDistance(float pDist, bool pRoad)
        {
            float d = pDist;
            if (d < 0f || d > 10000f) d = 0f;
            float r = TRANSPORT_BASE + TRANSPORT_PER_TILE * d;
            if (r > TRANSPORT_CAP) r = TRANSPORT_CAP;
            if (pRoad) r *= TRANSPORT_ROAD_DISCOUNT;
            return r;
        }

        internal static float TransportRate(City pFrom, City pTo)
        {
            float d = 0f; bool road = false;
            try { d = Dist(pFrom, pTo); } catch { d = 0f; }
            try { road = ZongFaZhiExt.States.RoadNetworkSystem.RoadConnected(pFrom, pTo); } catch { road = false; }
            return TransportRateForDistance(d, road);
        }

        /// <summary>钱转移的运输损耗：按两国首都距离（官道贯通 ×0.6）；amount < MIN → 0。返回要销毁的金币数。</summary>
        internal static int GoldTransferLoss(Kingdom pFrom, Kingdom pTo, int pAmount)
        {
            if (pFrom == null || pTo == null || pAmount < TRANSPORT_MIN_AMOUNT) return 0;
            float d = 0f; bool road = false;
            try
            {
                City a = pFrom.capital; City b = pTo.capital;
                if (a != null && b != null) { d = Dist(a, b); road = ZongFaZhiExt.States.RoadNetworkSystem.RoadConnected(a, b); }
            }
            catch { }
            float r = TransportRateForDistance(d, road);
            int loss = (int)Math.Ceiling(pAmount * (double)r);
            if (loss >= pAmount) loss = pAmount - 1;
            return loss < 0 ? 0 : loss;
        }

        private static void Persist(List<City> pCities)
        {
            for (int i = 0; i < pCities.Count; i++)
            {
                City c = pCities[i];
                if (c == null || c.data == null) continue;

                CityEconomy e = GetEcon(c);
                if (e == null) continue;

                try
                {
                    c.data.set(KeyProsperity, e.Prosperity);
                    c.data.set(KeyGold, e.Gold);
                    c.data.set(KeyTrade, e.TradeVolume);
                    c.data.set(KeyTax, e.TradeTax);
                    c.data.set(KeyYear, e.LastYear);
                }
                catch { }
            }
        }

        private static void LogDetail(string pMessage)
        {
            _logLines++;
            if (_logLines > MaxLogLines) return;
            ExtLog.Info(pMessage);
        }

        // ═══════════ 2026-12-18 财政：田赋+人丁税 / 岁拨回流 / EconDiag ═══════════

        private static long _lastGoldTotal = -1;

        /// <summary>田赋 + 人丁税（只抽城金>40 的富余 → 国库）；国库>100 的超出部分 50% 岁拨按人口回城。</summary>
        private static void TaxAndRebate(List<City> pCities, int pYear)
        {
            // ① 田赋 + 人丁税
            for (int i = 0; i < pCities.Count; i++)
            {
                City c = pCities[i];
                if (c == null || c.data == null) continue;
                Kingdom k = null; try { k = c.kingdom; } catch { k = null; }
                if (k == null) continue;
                int pop = 0; try { pop = c.getPopulationPeople(); } catch { pop = 0; }
                if (pop <= 0) continue;
                int crops = 0; try { if (c.calculated_crops != null) crops = c.calculated_crops.Count; } catch { crops = 0; }
                int poll = Math.Max(1, pop / 20);
                int land = crops / 400;
                int want = poll + land;
        // 2026-12-29：田赋/人丁税从城账实扣统一有效税额（E/朝龄漏损、公共财富正加成）。
        // 旧高E田丁税返还已并入统一征收率，不再额外退款或重复侵蚀。
        want = FiscalCreditSystem.EffectiveTaxAmount(k, want);
        if (want <= 0) continue;
        int take = FiscalCreditSystem.TakeCityCredit(c, want, LandTaxKeepGold);
        if (take <= 0) continue;
                try { AddTreasury(k, take); } catch { }
                int pollPart = Math.Min(take, poll);
                PollTax += pollPart;
                LandTax += take - pollPart;
                FiscalCreditSystem.NoteLandPollTax(k, take, pollPart);
            }

            // ② 岁拨回流：国库 > 100 的超出部分 50% 按人口拨回各城（城金有活水发工资→居民买粮→粮费/粮税回来）
            try
            {
                var ks = World.world.kingdoms.list;
                if (ks == null) return;
                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom k = ks[i];
                    if (k == null) continue;
                    int tr = 0; try { tr = GetTreasury(k); } catch { tr = 0; }
                    if (tr <= TreasuryRebateFloor) continue;
                    int rebate = (int)((tr - TreasuryRebateFloor) * TreasuryRebateShare);
                    if (rebate <= 0) continue;
                    List<City> cs = null;
                    try { cs = k.cities; } catch { cs = null; }
                    if (cs == null || cs.Count == 0) continue;
                    long totalPop = 0;
                    for (int j = 0; j < cs.Count; j++)
                    {
                        int p = 0; try { p = cs[j].getPopulationPeople(); } catch { p = 0; }
                        if (p > 0) totalPop += p;
                    }
                    if (totalPop <= 0) continue;
                    int given = 0;
                    for (int j = 0; j < cs.Count; j++)
                    {
                        City c = cs[j];
                        if (c == null || c.data == null) continue;
                        int p = 0; try { p = c.getPopulationPeople(); } catch { p = 0; }
                        if (p <= 0) continue;
                        int share = (int)((long)rebate * p / totalPop);
                        if (share <= 0) continue;
                        // 2026-12-25：岁拨拨的是财政信用，不是重新长出实体金币。
                        try { FiscalCreditSystem.AddCityCredit(c, share); given += share; } catch { }
                    }
                    if (given > 0)
                    {
                        int moved = 0;
                        try { moved = TakeTreasury(k, given); } catch { moved = 0; }
                        Rebates += moved;
                    }
                }
            }
            catch { }
        }

        /// <summary>年度财政诊断：总金（国库+城金+居民）、较上年、税分项、军费金/粮抵、岁拨。</summary>
        private static void DiagEconomy(int pYear, List<City> pCities,
            int pFt0, int pLt0, int pPt0, int pRb0, int pTt0, int pWg0, int pWfg0, int pWfu0, int pTl0, int pTlg0)
        {
            try
            {
                int cg = 0, hh = 0;
                for (int i = 0; i < pCities.Count; i++)
                {
                    City c = pCities[i];
                    if (c == null || c.data == null) continue;
                    try { cg += c.getResourcesAmount(R_Gold); } catch { }
                    int h = 0; try { c.data.get(KeyHousehold, out h, 0); } catch { }
                    hh += h;
                }
                int tr = 0;
                try
                {
                    var ks = World.world.kingdoms.list;
                    if (ks != null)
                        for (int i = 0; i < ks.Count; i++)
                        {
                            Kingdom k = ks[i];
                            if (k == null) continue;
                            try { tr += GetTreasury(k); } catch { }
                        }
                }
                catch { }
                long total = (long)tr + cg + hh;
                string d = _lastGoldTotal < 0 ? "—" : ((total - _lastGoldTotal >= 0 ? "+" : "") + (total - _lastGoldTotal));
                _lastGoldTotal = total;

                int lt = LandTax - pLt0, pt = PollTax - pPt0, ft = FoodTax - pFt0, tt = TradeTax - pTt0;
                int wg = ZongFaZhiExt.States.MoneyDiplomacySystem.WarCost - pWg0;
                int wfg = ZongFaZhiExt.States.MoneyDiplomacySystem.WarFoodGold - pWfg0;
                int wfu = ZongFaZhiExt.States.MoneyDiplomacySystem.WarFoodUnits - pWfu0;
                int rb = Rebates - pRb0;

                int tl = TransportLossUnits - pTl0;
                int tlg = ZongFaZhiExt.States.MoneyDiplomacySystem.TransferLossGold;   // 累计（MoneyDiag 同口径；原按年差值因时序常显 0）
                int mn = ZongFaZhiExt.States.MaintenanceSystem.LastNeed;
                int mf = ZongFaZhiExt.States.MaintenanceSystem.LastPaidFood;
                int mg = ZongFaZhiExt.States.MaintenanceSystem.LastPaidGold;
                int mc = ZongFaZhiExt.States.MaintenanceSystem.LastPaidCredit;
                int mct = ZongFaZhiExt.States.MaintenanceSystem.LastPaidFromCity;
                int mtr = ZongFaZhiExt.States.MaintenanceSystem.LastPaidFromTreasury;
                int ms = ZongFaZhiExt.States.MaintenanceSystem.LastShortfall;
                int mb = ZongFaZhiExt.States.MaintenanceSystem.LastBroken;
                int mr = ZongFaZhiExt.States.MaintenanceSystem.LastRepaired;
                ExtLog.Info($"EconDiag: {pYear} 年 —— 实体金 {total}（国库旧虚金 {tr} + 城金 {cg} + 居民旧虚金 {hh}；较上年 {d}）；税 田赋 {lt}+人丁 {pt}+粮税 {ft}+交易 {tt} = {lt + pt + ft + tt}；军费 旧金 {wg}+旧粮抵 {wfg}（{wfu} 粮）；岁拨 {rb}；维护 需 {mn}（财政信用实付 {mc}=城账 {mct}+国库 {mtr}；欠 {ms}；失修 {mb}、修复 {mr}）；运输损耗 粮 {tl} 单位/信用 {tlg}。财政信用总额见 FiscalDiag");
            }
            catch { }
        }

        private static void LogSummary(int pYear, List<City> pCities,
            int pT0, int pTu0, int pTr0, int pTg0, int pTx0, int pW0, int pF0)
        {
            int sumPros = 0;
            int n = 0;
            int markets = 0;

            for (int i = 0; i < pCities.Count; i++)
            {
                City c = pCities[i];
                if (c == null) continue;
                CityEconomy e = GetEcon(c);
                if (e == null) continue;
                sumPros += e.Prosperity;
                n++;
                if (HasMarket(c) || IsCommercial(c)) markets++;
            }

            float avg = n > 0 ? (float)sumPros / n : 0f;
            int transfers = Transfers - pT0;
            int units = TransferUnits - pTu0;
            int trades = Trades - pTr0;
            int gold = TradeGold - pTg0;
            int tax = TradeTax - pTx0;

            int wages = WagesPaid - pW0;
            int food = FoodSpent - pF0;
            int household = 0;
            try
            {
                for (int i = 0; i < pCities.Count; i++)
                {
                    City c = pCities[i];
                    if (c == null || c.data == null) continue;
                    int h0 = 0;
                    try { c.data.get(KeyHousehold, out h0, 0); } catch { h0 = 0; }
                    if (h0 > 0) household += h0;
                }
            }
            catch { }
            int treasury = 0;
            try
            {
                HashSet<long> seen = new HashSet<long>();
                for (int i = 0; i < pCities.Count; i++)
                {
                    City c = pCities[i];
                    if (c == null) continue;
                    Kingdom k = null;
                    try { k = c.kingdom; } catch { }
                    if (k == null) continue;
                    long kid = 0; try { kid = k.getID(); } catch { }
                    if (kid == 0 || seen.Contains(kid)) continue;
                    seen.Add(kid);
                    treasury += GetTreasury(k);
                }
            }
            catch { }

            string extra = _logLines > MaxLogLines ? $"，另省略 {_logLines - MaxLogLines} 条明细" : string.Empty;

            ExtLog.Info($"Economy: {pYear} 年：城市 {pCities.Count}（有市场 {markets}），平均繁荣 {avg:0}；" +
                        $"同国调拨 {transfers} 次/{units} 单位，市场交易 {trades} 笔/{gold} gold（税 {tax} 入国库，国库 {treasury}），工资 {wages}、居民粮费 {food}、居民储蓄 {household}{extra}");
        }
    }
}
