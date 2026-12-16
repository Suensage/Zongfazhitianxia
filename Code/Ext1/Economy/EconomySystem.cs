using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using ZongFaZhiExt.Cities;
using ZongFaZhiExt.Core;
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
    ///   ② 同国调拨（免费，真实搬资源）
    ///   ③ 市场买卖（gold 结算，真实搬资源与金币）
    ///   ④ 写 city.data + 汇总日志
    ///
    ///   首次进入世界（或换世界）：只建基线（快照），下一年才开始调拨/交易。
    /// </summary>
    internal static class EconomySystem
    {
        public static bool Enabled = true;

        // ═══════════ 商品与参数 ═══════════

        public const string R_Gold = "gold";

        /// <summary>可交易商品（顺序 = 调拨/买卖优先级：食物优先）。</summary>
        public static readonly string[] Commodities =
        {
            "meat", "wheat", "fish", "bread",
            "wood", "stone", "common_metals",
            "leather", "bones"
        };

        /// <summary>参与繁荣度统计的资源 = 商品 + gold。</summary>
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
            { "leather", 2 }, { "bones", 1 }
        };

        /// <summary>目标储备 / 人口（食物合计 = 1+1+0.5+0.5 = 3）。</summary>
        private static readonly Dictionary<string, float> TargetPerCapita = new Dictionary<string, float>
        {
            { "meat", 1.0f }, { "wheat", 1.0f }, { "fish", 0.5f }, { "bread", 0.5f },
            { "wood", 0.5f }, { "stone", 0.5f }, { "common_metals", 0.2f },
            { "leather", 0.2f }, { "bones", 0.1f }
        };

        /// <summary>金币目标储备（固定）。</summary>
        public const int GoldTarget = 50;
        /// <summary>市场买货时要保留的金库底（不花光）。</summary>
        public const int GoldReserveToKeep = 50;
        /// <summary>交易税（计入卖家城金库）。</summary>
        public const float TaxRate = 0.10f;
        /// <summary>跨国市场买卖最大距离（格）。</summary>
        public const float ForeignTradeRange = 120f;
        /// <summary>同国调拨：每年最多补足缺口的比例。</summary>
        public const float InternalCoverRatio = 0.5f;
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

        // ── 统计（累计）──
        public static int Transfers, TransferUnits, Trades, TradeGold, TradeTax;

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
            _year = int.MinValue;
            _worldSeed = int.MinValue;
            _worldObj = null;
            _logLines = 0;
            Transfers = TransferUnits = Trades = TradeGold = TradeTax = 0;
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

                PerfProbe.Run("Economy.Snapshot", () => { Snapshot(cities); }, "Economy.Snapshot: ");
                _logLines = 0;

                if (baseline)
                {
                    PerfProbe.Run("Economy.Persist", () => { Persist(cities); }, "Economy.Persist: ");
                    PerfProbe.Run("Economy.Cleanup", () => { Cleanup(cities); }, "Economy.Cleanup: ");
                    ExtLog.Info($"Economy: {year} 年 建立基线（城市 {cities.Count}），下一年开始调拨/交易。");
                    return;
                }

                int t0 = Transfers, tu0 = TransferUnits, tr0 = Trades, tg0 = TradeGold, tx0 = TradeTax;

                PerfProbe.Run("Economy.Transfers", () => { InternalTransfers(cities); }, "Economy.Transfers: ");
                PerfProbe.Run("Economy.Market", () => { MarketTrades(cities); }, "Economy.Market: ");

                PerfProbe.Run("Economy.Persist", () => { Persist(cities); }, "Economy.Persist: ");
                PerfProbe.Run("Economy.Cleanup", () => { Cleanup(cities); }, "Economy.Cleanup: ");

                LogSummary(year, cities, t0, tu0, tr0, tg0, tx0);
            }
            catch (Exception e)
            {
                ExtLog.Debug("Economy.AnnualTick: " + e.Message);
            }
        }

        public static string Stat()
        {
            return $"调拨 {Transfers} 次/{TransferUnits} 单位，交易 {Trades} 笔/{TradeGold} gold（税 {TradeTax}）";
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

        private static CityEconomy GetEcon(City pCity)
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
            return pId == "meat" || pId == "wheat" || pId == "fish" || pId == "bread";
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

                        int moved = MoveResource(srcCity, defCity, rid, amount);
                        if (moved <= 0) break;

                        srcB.Stock -= moved;
                        srcB.KnownDelta -= moved;
                        defB.Stock += moved;
                        defB.KnownDelta += moved;

                        budget[defIdx] -= moved;
                        if (budget[defIdx] < 0) budget[defIdx] = 0;

                        Transfers++;
                        TransferUnits += moved;

                        LogDetail($"Economy: [{srcCity.name}] → [{defCity.name}] 同国调拨 {rid} {moved}（余缺调剂，免费）");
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
                if (!HasMarket(buyer) && !IsCommercial(buyer)) continue;

                CityEconomy be = GetEcon(buyer);
                if (be == null) continue;

                for (int ri = 0; ri < Commodities.Length; ri++)
                {
                    string rid = Commodities[ri];

                    Balance bb = be.Get(rid);
                    if (bb.Deficit <= 0) continue;

                    bool foreign;
                    City seller = FindSeller(pCities, buyer, rid, out foreign);
                    if (seller == null) continue;

                    CityEconomy se = GetEcon(seller);
                    if (se == null) continue;
                    Balance sb = se.Get(rid);
                    if (sb.Surplus <= 0) continue;

                    int unit = TradeUnitPrice(buyer, seller, rid);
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

                    int tax = (int)(paid * TaxRate);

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

                    Trades++;
                    TradeGold += paid;
                    TradeTax += tax;

                    be.TradeVolume += paid;
                    se.TradeVolume += paid;
                    se.TradeTax += tax;

                    LogDetail($"Economy: [{buyer.name}] ← [{seller.name}] 买 {rid} {moved}，付 {paid} gold（税 {tax}；{(foreign ? "跨国" : "同国")}）");
                }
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

        private static float Dist(City pA, City pB)
        {
            try
            {
                return Vector2.Distance(pA.city_center, pB.city_center);
            }
            catch { return float.MaxValue; }
        }

        // ═══════════ 写档 / 日志 ═══════════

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

        private static void LogSummary(int pYear, List<City> pCities,
            int pT0, int pTu0, int pTr0, int pTg0, int pTx0)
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

            string extra = _logLines > MaxLogLines ? $"，另省略 {_logLines - MaxLogLines} 条明细" : string.Empty;

            ExtLog.Info($"Economy: {pYear} 年：城市 {pCities.Count}（有市场 {markets}），平均繁荣 {avg:0}；" +
                        $"同国调拨 {transfers} 次/{units} 单位，市场交易 {trades} 笔/{gold} gold（税 {tax}）{extra}");
        }
    }
}
