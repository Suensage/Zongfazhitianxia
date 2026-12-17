using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 需求2：归化度（Naturalization）—— 决定城市档位的长期数值。
    ///
    /// ═══ 与忠诚度的区别 ═══
    ///
    ///   忠诚度：短期波动（战争、叛乱、太守、军队占比）→ 决定是否叛乱
    ///   归化度：长期稳定（地理、文化、血缘、驻军、皇族）→ 决定城市档位
    ///
    /// ═══ 组成（用户最终规则）═══
    ///
    ///   复用原版忠诚度的四组因素（**不含类型因数**）：
    ///     2.3 城市规模：zones 领地
    ///     2.4 地理位置：distance 距离、capital 首都、connected 连通
    ///     2.5 新旧因素：new_city 新城、new_kingdom 超容量
    ///     2.7 文化认同：culture / language / religion / species / subspecies / clan
    ///
    ///   加上新增三项：
    ///     军队：+0.1 / 人
    ///     皇族：+0.5 / 人
    ///     超容量惩罚：-10 / 超容量城市
    ///
    /// ═══ 分档（用户指定 + 滞回 15）═══
    ///
    ///     归化度 &gt; 60          → 直属 Direct
    ///     10 &lt; 归化度 ≤ 60     → 藩属 Vassal
    ///     归化度 ≤ 10           → 羁縻 Jimi
    ///
    ///   滞回：跨档必须越过界线 15 分
    ///     藩属 → 直属：需 ≥ 75
    ///     直属 → 藩属：需 ≤ 45
    ///     羁縻 → 藩属：需 ≥ 25
    ///     藩属 → 羁縻：需 ≤ -5
    /// ═══
    /// </summary>
    internal static class CityNaturalization
    {
        // ═══════════ 参数 ═══════════

        /// <summary>直属线。</summary>
        public const int TIER_DIRECT = 60;
        /// <summary>羁縻线。</summary>
        public const int TIER_JIMI = 10;
        /// <summary>滞回宽度。</summary>
        public const int HYSTERESIS = 15;

        /// <summary>军队每人加分。</summary>
        public const float ARMY_PER_SOLDIER = 0.1f;
        /// <summary>皇族每人加分。</summary>
        public const float ROYAL_PER_PERSON = 0.5f;
        /// <summary>每个超容量城市的惩罚。</summary>
        public const float OVER_CAPACITY_PENALTY = 10f;

        /// <summary>
        /// 与首都不同大区的惩罚基础值（乘类型因数）。
        ///
        /// 归化度用 25，忠诚度也用 25（见 CityTierSystem）。
        /// 这一项让「地理大区」真正参与判定：
        /// 直属（因数 0）不受影响，藩属 -25，羁縻 -37.5。
        /// </summary>
        public const float REGION_PENALTY = 25f;

        // ═══════════ 状态 ═══════════

        /// <summary>归化度缓存：cityId → 归化度。</summary>
        private static readonly Dictionary<long, int> _nat = new Dictionary<long, int>();

        /// <summary>档位：cityId → 档位。</summary>
        private static readonly Dictionary<long, CityTier> _tier = new Dictionary<long, CityTier>();

        /// <summary>上次计算的年份。</summary>
        private static int _lastYear = int.MinValue;

        // 诊断
        public static int LastDirect, LastVassal, LastJimi;

        /// <summary>诊断：正在记录哪个城市的分解。</summary>
        private static long _diagCityId = -1;
        private static readonly List<string> _diagParts = new List<string>();

        /// <summary>
        /// 诊断：把某个城市的归化度逐项拆解打印出来。
        /// 由 UI 或日志调用。
        /// </summary>
        public static void DumpBreakdown(City pCity)
        {
            if (pCity == null) return;

            _diagParts.Clear();
            _diagCityId = pCity.getID();

            int total = Calculate(pCity);

            _diagCityId = -1;

            try
            {
                ExtLog.Info($"归化度分解 [{pCity.name}] 合计={total}");
                ExtLog.Info("  原版因素: " + string.Join(" ", _diagParts.ToArray()));
            }
            catch { }
        }
        public static bool Enabled = true;

        // ═══════════ 计算 ═══════════

        /// <summary>
        /// 计算单个城市的归化度。
        ///
        /// ═══ 关于首都的处理（重要）═══
        ///
        /// `City.isCapitalCity()` 只判断「是否等于当前所属王国的首都」。
        /// 所以占领别国首都后，该城归属新王国，但**不是**新王国的首都
        /// （新王国自己的首都在别处），此时它应该正常参与归化度计算。
        ///
        /// 早期版本在这里直接 `return 9999` 并跳过一切计算，
        /// 导致被占领的原首都城市永久显示 9999。
        ///
        /// 本版修正：
        ///   · 本国首都 → 返回 9999（并在 AnnualRefresh 里写回缓存）
        ///   · 其他城市（含被占领的原首都）→ 正常计算
        ///
        /// 档位判定同样在 GetTier 里处理：只有 isCapitalCity() 才强制 Direct。
        /// ═══
        /// </summary>
        public static int Calculate(City pCity)
        {
            if (pCity == null || pCity.data == null) return 0;

            // 本国首都：绝对忠诚（不参与计算，避免 distance 给自己扣分）
            bool isCapital = false;
            try { isCapital = pCity.isCapitalCity(); } catch { }

            if (isCapital) return CAPITAL_VALUE;

            float total = 0f;

            // ── 复用原版因素（去掉含类型因数的 population）──
            total += OriginalFactors(pCity);

            // ── 新增项 ──
            total += ArmyBonus(pCity);
            total += RoyalBonus(pCity);
            total += OverCapacityPenalty(pCity);
            total += RegionPenalty(pCity);

            return Mathf.RoundToInt(total);
        }

        /// <summary>本国首都的归化度。</summary>
        public const int CAPITAL_VALUE = 9999;
        /// <summary>
        /// 复用原版忠诚度的四组因素。
        ///
        /// 做法：直接调用 LoyaltyLibrary 里的资产委托，
        /// 但**跳过**含类型因数的因素（population）。
        ///
        /// 这样保证与原版口径完全一致，不会因为我重新实现而出偏差。
        /// </summary>
        // 2026-12-16 性能：OriginalFactors 原来**每个城市**都走一遍反射
        //   （FindGameType("AssetManager") + GetField + 每资产 GetField("id")/GetField("calc") + DynamicInvoke）→
        //   2048 图 74 城实测 AnnualRefresh 315~358ms（768 图 45 城才 42ms）。
        //   改为首次构建缓存（id → 强类型委托 LoyaltyDelegateCalc），之后直接调用。
        private sealed class FactorEntry
        {
            public string id;
            public LoyaltyDelegateCalc calc;
        }
        private static List<FactorEntry> _factorCache;
        private static bool _factorTried;

        private static List<FactorEntry> GetFactors()
        {
            if (_factorTried) return _factorCache;
            _factorTried = true;
            try
            {
                Type amType = CityTierSystem.FindGameType("AssetManager");
                if (amType == null) return null;

                FieldInfo fiLib = amType.GetField("loyalty_library",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (fiLib == null) return null;

                object lib = fiLib.GetValue(null);
                if (lib == null) return null;

                var assets = GetAssetList(lib);
                if (assets == null) return null;

                var list = new List<FactorEntry>();
                foreach (object asset in assets)
                {
                    if (asset == null) continue;
                    string id = GetAssetId(asset);
                    if (id == null || !IsNaturalizationFactor(id)) continue;

                    FieldInfo fc = asset.GetType().GetField("calc",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (fc == null) continue;

                    LoyaltyDelegateCalc del = fc.GetValue(asset) as LoyaltyDelegateCalc;
                    if (del == null) continue;

                    list.Add(new FactorEntry { id = id, calc = del });
                }
                _factorCache = list;
                ExtLog.Info($"CityNaturalization: 归化度原版因素缓存 {list.Count} 项（反射一次即可）");
                return list;
            }
            catch (Exception e)
            {
                ExtLog.Debug("CityNaturalization.GetFactors: " + e.Message);
                return null;
            }
        }

        private static float OriginalFactors(City pCity)
        {
            float sum = 0f;

            try
            {
                List<FactorEntry> factors = GetFactors();
                if (factors == null || factors.Count == 0) return 0f;

                for (int i = 0; i < factors.Count; i++)
                {
                    FactorEntry entry = factors[i];
                    int v = 0;
                    try { v = entry.calc(pCity); } catch { }
                    sum += v;

                    // 诊断：记录每项贡献
                    if (_diagCityId == pCity.getID())
                    {
                        _diagParts.Add($"{entry.id}={v}");
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("CityNaturalization.OriginalFactors: " + e.Message);
            }

            return sum;
        }

        /// <summary>
        /// 判断某个忠诚度因素是否属于归化度的组成。
        ///
        /// 只取 2.3 / 2.4 / 2.5 / 2.7 四组：
        ///   2.3 zones
        ///   2.4 distance, capital, connected_to_capital
        ///   2.5 new_city, new_kingdom
        ///   2.7 culture, language, religion, species, subspecies, clan
        ///
        /// 排除：population（含类型因数）、king_*, leader_*, mood,
        ///       superior_enemies, supreme_kingdom, second_best_kingdom, king_rule,
        ///       new_conquest, part_of_kingdom, loyalty_*（宗法制扩展）
        /// </summary>
        private static bool IsNaturalizationFactor(string pId)
        {
            switch (pId)
            {
                // 2.3 城市规模
                case "zones":
                // 2.4 地理位置
                case "distance":
                case "capital":
                case "connected_to_capital":
                // 2.5 新旧
                case "new_city":
                case "new_kingdom":
                // 2.7 文化认同
                case "culture":
                case "language":
                case "religion":
                case "species":
                case "subspecies":
                case "clan":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>军队加分：+0.1/人。</summary>
        private static float ArmyBonus(City pCity)
        {
            try
            {
                int soldiers = pCity.countWarriors();
                if (soldiers <= 0) return 0f;
                return soldiers * ARMY_PER_SOLDIER;
            }
            catch { return 0f; }
        }

        /// <summary>
        /// 皇族加分：+0.5/人。
        ///
        /// 「皇族」= 属于该国皇家氏族（kingdom.data.royal_clan_id）的居民。
        /// 统计该城内的所有此类单位。
        /// </summary>
        private static float RoyalBonus(City pCity)
        {
            try
            {
                Kingdom kingdom = pCity.kingdom;
                if (kingdom == null || kingdom.data == null) return 0f;

                // 皇家氏族 id（-1 表示无皇族）
                long royalClanId = GetRoyalClanId(kingdom);
                if (royalClanId < 0) return 0f;

                int count = 0;

                List<Actor> units = GetCityUnits(pCity);
                if (units == null) return 0f;

                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    if (a == null || a.data == null) continue;
                    if (a.clan == null) continue;

                    try
                    {
                        if (a.clan.getID() == royalClanId) count++;
                    }
                    catch { }
                }

                return count * ROYAL_PER_PERSON;
            }
            catch { return 0f; }
        }

        /// <summary>
        /// 与首都不同大区的惩罚。
        ///
        /// ═══ 规则（用户指定）═══
        ///
        ///   归化度：-25 × 类型因数
        ///   忠诚度：-25 × 类型因数（在 CityTierSystem 里）
        ///
        /// ═══ 为什么要归一化 ═══
        ///
        /// 大区数量随地图大小变化（小图 2 块，大地图可到 20+）。
        /// 直接扣固定 -25 会让大地图上的城市普遍被重罚，
        /// 小地图却几乎没有惩罚。
        ///
        /// 所以按「跨大区的数量」做轻度缩放：
        ///   相邻大区（跨 1 次）      ×1.0   → -25
        ///   隔 2 个大区（跨 2 次）   ×1.3   → -32.5
        ///   隔更远                   ×1.6   → -40（封顶）
        ///
        /// 这样「越远的异域越不服」，
        /// 又不会因为地图分块多就整体崩盘。
        /// ═══
        /// </summary>
        private static float RegionPenalty(City pCity)
        {
            try
            {
                Kingdom kingdom = pCity.kingdom;
                if (kingdom == null || kingdom.data == null) return 0f;

                City capital = kingdom.capital;
                if (capital == null) return 0f;

                // 首都自己不加罚（已在上层 return CAPITAL_VALUE）
                if (ReferenceEquals(capital, pCity)) return 0f;

                // 取两者所在大区
                GeoRegion.Area capArea = AreaOf(capital);
                GeoRegion.Area cityArea = AreaOf(pCity);

                if (capArea == null || cityArea == null) return 0f;   // 大区数据未就绪
                if (capArea.id == cityArea.id) return 0f;             // 同一大区，不罚

                float f = CityTierSystem.TierFactor(CityNaturalization.GetTier(pCity));
                if (f <= 0f) return 0f;                               // 直属不罚

                // 距离倍数（按两地直线距离粗算，越远罚越多）
                float mult = 1f;
                try
                {
                    float dx = pCity.city_center.x - capital.city_center.x;
                    float dy = pCity.city_center.y - capital.city_center.y;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);

                    // 每 250 格加 0.3 倍，封顶 1.6
                    mult = Mathf.Clamp(1f + dist / 250f * 0.3f, 1f, 1.6f);
                }
                catch { }

                return -REGION_PENALTY * f * mult;
            }
            catch { return 0f; }
        }

        /// <summary>取城市所在的大区（找不到返回 null）。</summary>
        private static GeoRegion.Area AreaOf(City pCity)
        {
            try
            {
                if (pCity == null) return null;

                List<GeoRegion.Area> areas = GeoRegion.GetShared(GeoRegion.WorldLand());
                if (areas == null || areas.Count == 0) return null;

                WorldTile tile = pCity.getTile();
                if (tile == null) return null;

                GeoRegion.Area area = GeoRegion.FindAreaOf(areas, tile);
                if (area != null && area.isFragment && area.owner != null) area = area.owner;
                return area;
            }
            catch { return null; }
        }

        /// <summary>
        /// 超容量惩罚：-10 × (城池数 - 容量)。
        ///
        /// 国家吃下超过自身承载能力的城市时，所有城市归化度下降。
        /// </summary>
        private static float OverCapacityPenalty(City pCity)
        {
            try
            {
                Kingdom kingdom = pCity.kingdom;
                if (kingdom == null || kingdom.data == null) return 0f;

                int max = kingdom.getMaxCities();
                int cur = kingdom.countCities();
                if (cur <= max) return 0f;

                return -(cur - max) * OVER_CAPACITY_PENALTY;
            }
            catch { return 0f; }
        }

        // ═══════════ 分档（含滞回） ═══════════

        /// <summary>
        /// 根据归化度与当前档位，决定新档位。
        ///
        /// 滞回规则：必须越过界线 ±15 才改变。
        /// </summary>
        public static CityTier ResolveTier(int pNaturalization, CityTier pCurrent)
        {
            switch (pCurrent)
            {
                case CityTier.Direct:
                    // 直属只在降到 45 以下才降级
                    if (pNaturalization <= TIER_DIRECT - HYSTERESIS) return CityTier.Vassal;
                    return CityTier.Direct;

                case CityTier.Jimi:
                    // 羁縻只在升到 25 以上才升级
                    if (pNaturalization >= TIER_JIMI + HYSTERESIS) return CityTier.Vassal;
                    return CityTier.Jimi;

                case CityTier.Vassal:
                default:
                    // 藩属：升到 75 以上成直属，降到 -5 以下成羁縻
                    if (pNaturalization >= TIER_DIRECT + HYSTERESIS) return CityTier.Direct;
                    if (pNaturalization <= TIER_JIMI - HYSTERESIS) return CityTier.Jimi;
                    return CityTier.Vassal;
            }
        }

        // ═══════════ 年度更新 ═══════════

        /// <summary>每年刷新一次所有城市的归化度与档位。</summary>
        public static void AnnualRefresh()
        {
            if (!Enabled) return;

            try
            {
                int year = Date.getCurrentYear();
                if (year == _lastYear) return;
                _lastYear = year;

                if (World.world == null || World.world.cities == null) return;

                List<City> cities = World.world.cities.list;
                if (cities == null) return;

                int direct = 0, vassal = 0, jimi = 0;

                for (int i = 0; i < cities.Count; i++)
                {
                    City city = cities[i];
                    if (city == null || city.data == null || city.isRekt()) continue;
                    // 2026-12-20：流寇营寨不算归化度/档位
                    try { if (ZongFaZhiExt.States.StateKindSystem.GetCityKind(city) == ZongFaZhiExt.States.StateKind.BanditCamp) continue; } catch { }

                    // ★ 首都单独处理：值恒为 CAPITAL_VALUE，档位恒为 Direct
                    //   并且**必须写回缓存**，否则「被占领后不再是首都」时
                    //   会读到上一次留下的旧值（9999 / 直属）。
                    bool isCapital = false;
                    try { isCapital = city.isCapitalCity(); } catch { }

                    int nat;
                    CityTier newTier;

                    if (isCapital)
                    {
                        nat = CAPITAL_VALUE;
                        newTier = CityTier.Direct;
                        _nat[city.getID()] = nat;
                        _tier[city.getID()] = newTier;   // ← 关键：写回缓存

                        direct++;
                        continue;
                    }

                    // 非首都（含被占领的原首都）：正常计算
                    nat = Calculate(city);
                    _nat[city.getID()] = nat;

                    CityTier oldTier = GetTierRaw(city);
                    newTier = ResolveTier(nat, oldTier);

                    if (newTier != oldTier)
                    {
                        _tier[city.getID()] = newTier;
                        ExtLog.Info($"CityNaturalization: {city.name} 档位 {TierName(oldTier)} → {TierName(newTier)}" +
                                    $"（归化度 {nat}）");

                        // 记入国史 + 飞字
                        try
                        {
                            ZongFaZhiExt.Chronicle.Ext1Chronicle.TierChanged(
                                city.kingdom, city, oldTier, newTier);
                        }
                        catch (Exception ce) { ExtLog.Debug("档位事件记录失败 " + ce.Message); }
                    }

                    switch (newTier)
                    {
                        case CityTier.Direct: direct++; break;
                        case CityTier.Jimi: jimi++; break;
                        default: vassal++; break;
                    }
                }

                LastDirect = direct;
                LastVassal = vassal;
                LastJimi = jimi;

                ExtLog.Info($"CityNaturalization: 年度档位统计 直属 {direct} / 藩属 {vassal} / 羁縻 {jimi}");

                // 诊断：每年打印前 3 个非首都城市的归化度分解
                int dumped = 0;
                for (int i = 0; i < cities.Count && dumped < 3; i++)
                {
                    City c = cities[i];
                    if (c == null || c.data == null || c.isRekt()) continue;
                    try { if (c.isCapitalCity()) continue; } catch { }
                    DumpBreakdown(c);
                    dumped++;
                }
            }
            catch (Exception e)
            {
                ExtLog.Warn("CityNaturalization.AnnualRefresh: " + e.Message);
            }
        }

        // ═══════════ 易主即时刷新 ═══════════

        /// <summary>
        /// 单个城市立即重算归化度与档位。
        ///
        /// 用于「城市易主」这类需要立刻生效的场合：
        /// 攻占、归附、建国、新建城市。
        ///
        /// 不等到年度结算，避免玩家看到旧数据。
        /// </summary>
        public static void RefreshCity(City pCity)
        {
            if (pCity == null || pCity.data == null) return;

            try
            {
                long id = pCity.getID();

                bool isCapital = false;
                try { isCapital = pCity.isCapitalCity(); } catch { }

                if (isCapital)
                {
                    _nat[id] = CAPITAL_VALUE;
                    _tier[id] = CityTier.Direct;
                    return;
                }

                int nat = Calculate(pCity);
                _nat[id] = nat;

                CityTier oldTier = GetTierRaw(pCity);
                CityTier newTier = ResolveTier(nat, oldTier);
                _tier[id] = newTier;

                if (newTier != oldTier)
                {
                    ExtLog.Info($"CityNaturalization: {pCity.name} 易主 → 档位 " +
                                $"{TierName(oldTier)} → {TierName(newTier)}（归化度 {nat}）");

                    try
                    {
                        ZongFaZhiExt.Chronicle.Ext1Chronicle.TierChanged(
                            pCity.kingdom, pCity, oldTier, newTier);
                    }
                    catch (Exception ce) { ExtLog.Debug("档位事件记录失败 " + ce.Message); }
                }
                else if (ExtLog.Verbose)
                {
                    ExtLog.Debug($"CityNaturalization: {pCity.name} 易主刷新，档位 {TierName(newTier)}（归化度 {nat}）");
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("CityNaturalization.RefreshCity: " + e.Message);
            }
        }

        /// <summary>安装易主即时刷新的补丁。</summary>
        public static void InstallOwnerChangeHook(HarmonyLib.Harmony pHarmony)
        {
            try
            {
                Type tCity = typeof(City);
                System.Reflection.MethodInfo m = tCity.GetMethod("setKingdom",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Instance);

                if (m == null)
                {
                    ExtLog.Warn("CityNaturalization: 未找到 City.setKingdom，易主刷新不可用");
                    return;
                }

                pHarmony.Patch(m,
                    postfix: new HarmonyLib.HarmonyMethod(typeof(CityNaturalization), nameof(SetKingdomPostfix)));

                ExtLog.Info("CityNaturalization: 已挂 City.setKingdom（易主即时刷新档位）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("CityNaturalization: setKingdom 挂载失败 " + e.Message);
            }
        }

        /// <summary>
        /// setKingdom 之后：立刻重算该城的归化度与档位。
        ///
        /// setKingdom 是所有易主的统一入口：
        ///   BehJoinCity.execute       （被别国吸收）
        ///   City.joinAnotherKingdom   （归附）
        ///   City.makeOwnKingdom       （独立建国）
        ///   City.newForceKingdomEvent （外力建国）
        ///   City.turnCityToNeutral    （变中立）
        ///   CityManager.newCity       （新建城市）
        ///   City.loadCity             （读档）
        /// </summary>
        private static void SetKingdomPostfix(City __instance)
        {
            RefreshCity(__instance);
        }

        // ═══════════ 查询 ═══════════

        /// <summary>
        /// 只读缓存档位，不做首都判断。
        /// 供 AnnualRefresh 用（那里已经单独处理了首都）。
        /// </summary>
        private static CityTier GetTierRaw(City pCity)
        {
            if (pCity == null) return CityTier.Vassal;
            CityTier t;
            if (_tier.TryGetValue(pCity.getID(), out t)) return t;
            return CityTier.Vassal;
        }

        public static CityTier GetTier(City pCity)
        {
            if (pCity == null) return CityTier.Vassal;

            // 只有「本国首都」强制直属。
            // 被占领的原首都（已归属新王国但非其首都）走正常档位。
            try { if (pCity.isCapitalCity()) return CityTier.Direct; } catch { }

            // 据点固定直属（需求22：不参与三档，反叛概率 0、军队系数 1.0）
            try { if (ZongFaZhiExt.States.StateKindSystem.GetCityKind(pCity) == ZongFaZhiExt.States.StateKind.Stronghold) return CityTier.Direct; } catch { }

            CityTier t;
            if (_tier.TryGetValue(pCity.getID(), out t)) return t;
            return CityTier.Vassal;
        }

        public static int GetNaturalization(City pCity)
        {
            if (pCity == null) return 0;

            // 本国首都：永远返回固定值（不依赖缓存，
            // 避免「占领别国首都」后沿用旧的 9999）
            bool isCapital = false;
            try { isCapital = pCity.isCapitalCity(); } catch { }
            if (isCapital) return CAPITAL_VALUE;

            int v;
            if (_nat.TryGetValue(pCity.getID(), out v)) return v;
            return Calculate(pCity);
        }

        public static string TierName(CityTier pTier)
        {
            switch (pTier)
            {
                case CityTier.Direct: return "直属";
                case CityTier.Jimi: return "羁縻";
                default: return "藩属";
            }
        }

        /// <summary>强制设置档位（调试/UI 用，不走滞回）。</summary>
        public static void ForceTier(City pCity, CityTier pTier)
        {
            if (pCity == null) return;
            _tier[pCity.getID()] = pTier;
            ExtLog.Info($"CityNaturalization: 强制设置 {pCity.name} 为 {TierName(pTier)}");
        }

        public static void ResetWorld()
        {
            _nat.Clear();
            _tier.Clear();
            _lastYear = int.MinValue;
            LastDirect = LastVassal = LastJimi = 0;
            CityTierSystem.ResetWorld();
        }

        // ═══════════ 反射工具 ═══════════

        private static System.Collections.IList GetAssetList(object pLibrary)
        {
            try
            {
                Type t = pLibrary.GetType();
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                foreach (string n in new[] { "list", "_list", "assets", "_assets" })
                {
                    FieldInfo f = t.GetField(n, F);
                    if (f == null) continue;
                    var v = f.GetValue(pLibrary) as System.Collections.IList;
                    if (v != null) return v;
                }
            }
            catch { }
            return null;
        }

        private static string GetAssetId(object pAsset)
        {
            try
            {
                FieldInfo f = pAsset.GetType().GetField("id",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f != null ? f.GetValue(pAsset) as string : null;
            }
            catch { return null; }
        }

        private static int InvokeCalc(object pAsset, City pCity)
        {
            try
            {
                FieldInfo f = pAsset.GetType().GetField("calc",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return 0;

                var d = f.GetValue(pAsset) as Delegate;
                if (d == null) return 0;

                object r = d.DynamicInvoke(new object[] { pCity });
                return r is int i ? i : 0;
            }
            catch { return 0; }
        }

        private static FieldInfo _fiRoyalClan;
        private static bool _royalClanTried;

        private static long GetRoyalClanId(Kingdom pKingdom)
        {
            try
            {
                if (pKingdom == null || pKingdom.data == null) return -1L;

                FieldInfo f = _fiRoyalClan;
                if (f == null)
                {
                    if (_royalClanTried) return -1L;
                    _royalClanTried = true;
                    f = pKingdom.data.GetType().GetField("royal_clan_id",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _fiRoyalClan = f;
                }
                if (f == null) return -1L;

                object v = f.GetValue(pKingdom.data);
                return v is long l ? l : -1L;
            }
            catch { return -1L; }
        }

        private static PropertyInfo _piCityUnits;
        private static FieldInfo _fiCityUnits;
        private static bool _cityUnitsTried;

        private static List<Actor> GetCityUnits(City pCity)
        {
            try
            {
                if (!_cityUnitsTried)
                {
                    _cityUnitsTried = true;
                    const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    _piCityUnits = typeof(City).GetProperty("units", F);
                    if (_piCityUnits == null)
                    {
                        _fiCityUnits = typeof(City).GetField("units", F);
                        if (_fiCityUnits == null) _fiCityUnits = typeof(City).GetField("_units", F);
                    }
                }

                if (_piCityUnits != null) return _piCityUnits.GetValue(pCity, null) as List<Actor>;
                if (_fiCityUnits != null) return _fiCityUnits.GetValue(pCity) as List<Actor>;
            }
            catch { }

            return null;
        }
    }
}
