using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>城市档位。</summary>
    internal enum CityTier
    {
        /// <summary>直属：绝对忠诚，永不因忠诚低而叛乱。</summary>
        Direct = 0,
        /// <summary>藩属：标准忠诚要求。</summary>
        Vassal = 1,
        /// <summary>羁縻：忠诚要求最低，最容易反叛。</summary>
        Jimi = 2
    }

    /// <summary>
    /// 需求2：城市三档制 + 忠诚度因素改写。
    ///
    /// ═══ 三档定义（用户确认）═══
    ///
    ///   直属 Direct（类型因数 0）
    ///     · 绝对忠诚：所有负面因素乘 0
    ///     · 首都永远属于直属，永不反叛
    ///
    ///   藩属 Vassal（类型因数 1.0）
    ///     · 标准忠诚要求
    ///
    ///   羁縻 Jimi（类型因数 1.5）
    ///     · 忠诚要求最低，负面因素放大 1.5 倍
    ///
    /// ═══ 忠诚度改写（用户指定只改人口因素 + 新增 3 项）═══
    ///
    ///   ① 人口因素（替换原 population）
    ///        20 - (该城人口 / 国家总人口) × 50 × 类型因数
    ///
    ///   ② 军队因素（新增）
    ///        -(该城军队 / 国家总军队) × 30 × 类型因数
    ///
    ///   ③ 近期叛乱（新增）
    ///        -20 × (国家最近 5 年叛乱次数)，至多 -100
    ///        注意：是**国家**的叛乱次数，不是城市的
    ///
    ///   ④ 太守身份（新增）
    ///        太守是本城人 → +25
    ///
    ///   ⑤ 战争人口损失（新增）
    ///        (当前人口 - 去年人口) × 类型因数 × 100
    ///        注意：人口减少时为负值（忠诚下降）
    /// ═══
    /// </summary>
    internal static class CityTierSystem
    {
        // ═══════════ 常量 ═══════════

        /// <summary>类型因数（用户指定：直属 0、藩属 1、羁縻 1.5）。</summary>
        public static float TierFactor(CityTier pTier)
        {
            switch (pTier)
            {
                case CityTier.Direct: return 0f;
                case CityTier.Vassal: return 1f;
                case CityTier.Jimi: return 1.5f;
                default: return 1f;
            }
        }

        /// <summary>人口因素的基础值。</summary>
        public const float POP_BASE = 20f;
        /// <summary>人口因素的系数。</summary>
        public const float POP_SCALE = 50f;
        /// <summary>军队因素的系数。</summary>
        public const float ARMY_SCALE = 30f;
        /// <summary>每次叛乱的扣分。</summary>
        public const float REBELLION_PENALTY = 20f;
        /// <summary>叛乱扣分上限。</summary>
        public const float REBELLION_CAP = 100f;
        /// <summary>叛乱的追溯年数。</summary>
        public const int REBELLION_WINDOW = 5;
        /// <summary>本城人太守加分。</summary>
        public const float LOCAL_LEADER_BONUS = 25f;
        /// <summary>战争人口损失系数。</summary>
        public const float WAR_POP_SCALE = 100f;

        /// <summary>
        /// 与首都不同大区的忠诚度惩罚（乘类型因数）。
        /// 与归化度同口径：25 × 因数。
        /// </summary>
        public const float REGION_PENALTY = 25f;

        // ═══════════ 规模惩罚（用户指定）═══════════
        //
        // 国家越大越难统治。按城市档位分别计权：
        //   直属 -4 / 座
        //   藩属 -1.5 / 座
        //   羁縻 -0.8 / 座
        //
        // 计的是「本国全部城市」，对本国每一座城的忠诚度都施加同样的惩罚。

        /// <summary>直属城市的规模惩罚权重。</summary>
        public const float SCALE_PENALTY_DIRECT = 4f;
        /// <summary>藩属城市的规模惩罚权重。</summary>
        public const float SCALE_PENALTY_VASSAL = 1.5f;
        /// <summary>羁縻城市的规模惩罚权重。</summary>
        public const float SCALE_PENALTY_JIMI = 0.8f;

        /// <summary>
        /// 直属城市的忠诚加成。
        ///
        /// 直属城同样累加全部因素（含国家规模惩罚），最后加这个正值保证为正、
        /// 且明显高于其它档位——它不会反叛（叛乱判定按档位硬跳过直属），
        /// 这个加成只是为了在数值上体现「核心领土更忠诚」。
        /// </summary>
        public const float DIRECT_LOYALTY_BONUS = 60f;

        /// <summary>
        /// 超出城池上限时的忠诚惩罚：每超一座 -10。
        ///
        /// 原版上限是 `Kingdom.getMaxCities()` = 文明基础城数 + 国王「cities」属性。
        /// 正常扩张到上限就停（AI 不再建城），但**武力征服不受此限**，
        /// 于是可以通过打下来的城超限——这是原版没有代价的空子。
        ///
        /// 这里让超限对每座城的忠诚生效，超得越多越不稳。
        /// </summary>
        public const float CITY_OVER_CAP_PENALTY = 10f;

        // ═══════════ 状态 ═══════════


        /// <summary>出生地档案：actorId → 出生城市 id。</summary>
        private static readonly Dictionary<long, long> _birthCity = new Dictionary<long, long>();

        /// <summary>国家叛乱记录：kingdomId → 叛乱年份列表。</summary>
        private static readonly Dictionary<long, List<int>> _rebellionYears = new Dictionary<long, List<int>>();

        /// <summary>去年人口快照：kingdomId → 人口。</summary>
        private static readonly Dictionary<long, int> _lastPopulation = new Dictionary<long, int>();

        /// <summary>人口快照对应的年份。</summary>
        private static int _popSnapshotYear = int.MinValue;

        /// <summary>国家总人口缓存（每年一次）。</summary>
        private static readonly Dictionary<long, int> _kingdomPopCache = new Dictionary<long, int>();
        /// <summary>国家总军队缓存（每年一次）。</summary>
        private static readonly Dictionary<long, int> _kingdomArmyCache = new Dictionary<long, int>();
        private static int _totalCacheYear = int.MinValue;

        private static bool _patched;
        private static bool _applied;

        // 诊断
        public static int Calls;

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ★ LoyaltyCalculator 在「全局命名空间」，属于游戏程序集
            //   ZfzBridge 只查宗法制程序集，所以这里要直接查游戏程序集
            Type t = FindGameType("LoyaltyCalculator");
            if (t == null)
            {
                ExtLog.Warn("CityTier: 未找到 LoyaltyCalculator");
                return;
            }

            MethodInfo m = ZfzBridge.FindMethod(t, "calculate", 1);
            if (m == null)
            {
                ExtLog.Warn("CityTier: 未找到 LoyaltyCalculator.calculate");
                return;
            }

            try
            {
                pHarmony.Patch(m,
                    prefix: new HarmonyMethod(typeof(CityTierSystem), nameof(CalculatePrefix)));
                _patched = true;
                ExtLog.Info("CityTier: 已接管 LoyaltyCalculator.calculate（三档忠诚度系统）");

                // 城市易主时立即刷新归化度与档位
                CityNaturalization.InstallOwnerChangeHook(pHarmony);
            }
            catch (Exception e)
            {
                ExtLog.Warn("CityTier: 挂载失败 " + e.Message);
            }
        }

        /// <summary>
        /// 在游戏程序集（Assembly-CSharp）里按名字找类型。
        ///
        /// 为什么不用 ZfzBridge.FindType：
        ///   它只查宗法制程序集，而 LoyaltyCalculator / LoyaltyLibrary /
        ///   AssetManager 这些都在游戏本体的全局命名空间里。
        /// </summary>
        internal static Type FindGameType(string pName)
        {
            try
            {
                // ① 从已知的游戏类型反查它的程序集
                Assembly game = typeof(City).Assembly;

                Type t = game.GetType(pName, false);
                if (t != null) return t;

                // ② 遍历该程序集
                foreach (Type x in game.GetTypes())
                {
                    if (x.Name == pName) return x;
                }
            }
            catch { }

            // ③ 兜底：遍历所有已加载程序集
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        foreach (Type x in asm.GetTypes())
                        {
                            if (x.Name == pName) return x;
                        }
                    }
                    catch { }
                }
            }
            catch { }

            return null;
        }

        // ═══════════ 忠诚度计算 ═══════════

        /// <summary>
        /// 完全接管忠诚度计算。
        ///
        /// 保留原有的绝大部分因素，只替换人口因素，并追加 4 个新因素。
        /// </summary>
        private static bool CalculatePrefix(City __0, ref int __result)
        {
            if (!_applied) return true;   // 未启用时走原版

            try
            {
                City city = __0;
                if (city == null || city.kingdom == null) return true;

                Calls++;

                // 首都永远不反叛，按直属处理
                if (city.isCapitalCity())
                {
                    __result = 0;
                    return false;
                }

                // 中立国无忠诚度
                if (city.kingdom.isNeutral())
                {
                    __result = 0;
                    return false;
                }

                CityTier tier = GetTier(city);
                float f = TierFactor(tier);
                bool isDirect = tier == CityTier.Direct;

                // ═══ 直属也走完整公式 ═══
                //
                // 原来直属直接 `__result = 999; return;`，把后面所有因素都跳过了
                // ——包括 ⑦ 国家规模惩罚。于是「城池越多越不稳」对直属城完全失效，
                // 而直属往往是大国的主要构成。
                //
                // 现在直属同样累加全部因素，最后再加一个固定忠诚加成：
                //   · 数值从 999 变成「真实值 + 加成」，随国势变化，规模惩罚看得见
                //   · 叛乱判定本来就按档位硬跳过直属（CityRebellionSystem 里
                //     `if (tier == Direct) return false;`），所以降不降都不会反
                // ═══
                float total = 0f;

                // 原有因素（跳过原 population，因为被替换）
                total += OriginalFactorsExceptPopulation(city);

                // ① 人口因素（替换版）
                total += PopulationFactor(city, f);

                // ② 军队因素
                total += ArmyFactor(city, f);

                // ③ 近期叛乱（国家级）
                total += RecentRebellionFactor(city);

                // ④ 太守身份
                total += LocalLeaderFactor(city);

                // ⑤ 战争人口损失
                total += WarPopulationFactor(city, f);

                // ⑥ 异大区惩罚
                total += RegionPenalty(city, f);

                // ⑦ 国家规模惩罚
                total += ScalePenalty(city);

                // ⑧ 超出城池上限（每超一座 -10）
                total += OverCapPenalty(city);

                // 直属核心加成
                if (isDirect) total += DIRECT_LOYALTY_BONUS;

                __result = Mathf.RoundToInt(total);
                return false;
            }
            catch (Exception e)
            {
                ExtLog.Debug("CityTier.Calculate: " + e.Message);
                return true;   // 出错就走原版
            }
        }

        // ═══════════ 新因素 ═══════════

        /// <summary>① 人口因素：20 - (该城人口/国家总人口) × 50 × 因数。</summary>
        private static float PopulationFactor(City pCity, float pFactor)
        {
            try
            {
                int cityPop = pCity.getPopulationPeople();
                int kingdomPop = GetKingdomPopulation(pCity.kingdom);
                if (kingdomPop <= 0) return POP_BASE;

                float ratio = Mathf.Clamp01((float)cityPop / kingdomPop);
                return POP_BASE - ratio * POP_SCALE * pFactor;
            }
            catch { return POP_BASE; }
        }

        /// <summary>② 军队因素：-(该城军队/国家总军队) × 30 × 因数。</summary>
        private static float ArmyFactor(City pCity, float pFactor)
        {
            try
            {
                int cityArmy = pCity.countWarriors();
                int kingdomArmy = GetKingdomArmy(pCity.kingdom);
                if (kingdomArmy <= 0) return 0f;

                float ratio = Mathf.Clamp01((float)cityArmy / kingdomArmy);
                return -ratio * ARMY_SCALE * pFactor;
            }
            catch { return 0f; }
        }

        /// <summary>③ 近期叛乱：-20 × 国家最近 5 年叛乱次数（至多 -100）。</summary>
        private static float RecentRebellionFactor(City pCity)
        {
            try
            {
                int year = Date.getCurrentYear();
                int count = CountRecentRebellions(pCity.kingdom.getID(), year);
                return -Mathf.Min(REBELLION_CAP, count * REBELLION_PENALTY);
            }
            catch { return 0f; }
        }

        /// <summary>④ 太守身份：本城人 +25。</summary>
        private static float LocalLeaderFactor(City pCity)
        {
            try
            {
                Actor leader = pCity.leader;
                if (leader == null || leader.data == null) return 0f;

                long leaderId = leader.getID();
                long birth;
                if (!_birthCity.TryGetValue(leaderId, out birth)) return 0f;

                return birth == pCity.getID() ? LOCAL_LEADER_BONUS : 0f;
            }
            catch { return 0f; }
        }

        /// <summary>
        /// ⑤ 战争人口损失 / 和平人口增长。
        ///
        /// ═══ 公式（用户最终确认）═══
        ///
        ///   Δ = 现在人口 - 去年人口
        ///   r = Δ / 现在人口
        ///
        ///   人口增长（Δ &gt; 0）：r × 100 / 类型因数   → 正贡献
        ///   人口减少（Δ &lt; 0）：r × 100 × 类型因数   → 负贡献
        ///
        /// ═══ 设计意图 ═══
        ///
        ///   · 增长时除以因数：羁縻对增长不敏感（÷1.5 = 打 6.7 折）
        ///   · 减少时乘以因数：羁縻对损失更敏感（×1.5 = 惩罚放大）
        ///
        ///   效果：羁縻既"奖励迟钝"又"惩罚更重"，符合羁縻的属性。
        ///
        /// ═══ 数值参考 ═══
        ///
        ///   国家人口 5000 → 4000（-20%）：
        ///     藩属：-20 × 1   = -20
        ///     羁縻：-20 × 1.5 = -30
        ///
        ///   国家人口 5000 → 2500（-50%）：
        ///     藩属：-50 × 1   = -50
        ///     羁縻：-50 × 1.5 = -75
        /// ═══
        /// </summary>
        private static float WarPopulationFactor(City pCity, float pFactor)
        {
            try
            {
                // 防除零（直属已提前返回，但保险起见）
                if (pFactor <= 0.0001f) return 0f;

                long kid = pCity.kingdom.getID();
                int last;
                if (!_lastPopulation.TryGetValue(kid, out last)) return 0f;   // 无去年记录
                if (last <= 0) return 0f;

                int now = GetKingdomPopulation(pCity.kingdom);

                // 现在人口为 0：视为 100% 损失
                if (now <= 0)
                {
                    return -1f * 100f * pFactor;
                }

                int delta = now - last;
                if (delta == 0) return 0f;

                float r = (float)delta / now;   // 归一化增长率（-1 ~ +很多）

                // 人口增长 → 除以因数；人口减少 → 乘以因数
                if (delta > 0)
                    return r * 100f / pFactor;
                else
                    return r * 100f * pFactor;
            }
            catch { return 0f; }
        }

        /// <summary>
        /// ⑥ 与首都不同大区的惩罚：-25 × 类型因数（含距离倍数）。
        ///
        /// 与归化度里的同名因素口径一致，保证「忠诚度」和「归化度」
        /// 对地理归属的判断不打架。
        /// </summary>
        /// <summary>
        /// ⑦ 国家规模惩罚：-5×直属 -2×藩属 -1×羁縻。
        ///
        /// ═══ 为什么需要 ═══
        ///
        /// 原版只有「朝代阶段」影响忠诚，且最差也只到 0（现在改到 -40 了）。
        /// 但没有任何机制让「国家越大越不稳」。
        ///
        /// 真实历史里，大帝国需要交通、通讯、行政来维持统治，
        /// 距离越远、层级越多，控制力越弱。
        ///
        /// 这个惩罚按城市档位加权：
        ///   直属城市（核心）每座扣 5
        ///   藩属城市（一般）每座扣 2
        ///   羁縻城市（边远）每座扣 1
        ///
        /// 结果：一个 20 座直属城的大帝国，所有城市忠诚 -100。
        /// ═══
        /// </summary>
        /// <summary>
        /// ⑧ 超出城池上限的惩罚：每超一座 -10。
        ///
        /// ═══ 为什么需要 ═══
        ///
        /// 原版城池上限是 `Kingdom.getMaxCities()`（文明基础城数 + 国王「cities」属性）。
        /// 正常建城到上限 AI 就停了，但**武力征服不看这个上限**——
        /// 大国可以靠打仗把城数堆到远超上限，而没有任何代价。
        ///
        /// 这里让超限影响每座城的忠诚：超得越多，全国越不稳。
        /// 直属城也一起算（直属同样累加全部因素），只是它有 +60 加成，不会因此反叛。
        /// ═══
        /// </summary>
        private static float OverCapPenalty(City pCity)
        {
            try
            {
                Kingdom kingdom = pCity.kingdom;
                if (kingdom == null || kingdom.data == null) return 0f;

                int cap = 1;
                try { cap = kingdom.getMaxCities(); } catch { }
                if (cap < 1) cap = 1;

                int count = 0;
                try { count = kingdom.countCities(); } catch { }

                int over = count - cap;
                if (over <= 0) return 0f;

                float penalty = over * CITY_OVER_CAP_PENALTY;

                // 诊断：每个国家只打一次
                if (_overCapLogged.Add(kingdom.getID()))
                {
                    ExtLog.Info($"超限惩罚: [{kingdom.name}] 城 {count} / 上限 {cap} " +
                                $"超 {over} 座 → 每城忠诚 -{penalty:F0}");
                }

                return -penalty;
            }
            catch { return 0f; }
        }

        private static readonly HashSet<long> _overCapLogged = new HashSet<long>();

        /// <summary>供 UI 显示用。</summary>
        internal static float OverCapPenaltyForDisplay(City pCity)
            => pCity == null ? 0f : OverCapPenalty(pCity);

        private static float ScalePenalty(City pCity)
        {
            try
            {
                Kingdom kingdom = pCity.kingdom;
                if (kingdom == null || kingdom.data == null) return 0f;

                int direct = 0, vassal = 0, jimi = 0;

                List<City> cities = kingdom.cities;
                if (cities == null) return 0f;

                for (int i = 0; i < cities.Count; i++)
                {
                    City c = cities[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt()) continue; } catch { }
                    // 2026-12-20：流寇营寨不计入城市档位统计
                    try { if (ZongFaZhiExt.States.StateKindSystem.GetCityKind(c) == ZongFaZhiExt.States.StateKind.BanditCamp) continue; } catch { }

                    switch (CityNaturalization.GetTier(c))
                    {
                        case CityTier.Direct: direct++; break;
                        case CityTier.Jimi: jimi++; break;
                        default: vassal++; break;
                    }
                }

                float penalty = direct * SCALE_PENALTY_DIRECT
                              + vassal * SCALE_PENALTY_VASSAL
                              + jimi * SCALE_PENALTY_JIMI;

                if (penalty <= 0f) return 0f;

                // 诊断：只对第一座城打印，避免刷屏
                if (_scaleDiagCount < 3 && cities.Count > 0 && ReferenceEquals(cities[0], pCity))
                {
                    _scaleDiagCount++;
                    ExtLog.Info($"规模惩罚: [{kingdom.name}] 直属{direct} 藩属{vassal} 羁縻{jimi} " +
                                $"→ 每城忠诚 {(-penalty):F0}");
                }

                return -penalty;
            }
            catch { return 0f; }
        }

        private static int _scaleDiagCount;

        private static float RegionPenalty(City pCity, float pFactor)
        {
            try
            {
                if (pFactor <= 0f) return 0f;   // 直属不罚

                Kingdom kingdom = pCity.kingdom;
                if (kingdom == null) return 0f;

                City capital = kingdom.capital;
                if (capital == null) return 0f;
                if (ReferenceEquals(capital, pCity)) return 0f;

                GeoRegion.Area capArea = AreaOf(capital);
                GeoRegion.Area cityArea = AreaOf(pCity);
                if (capArea == null || cityArea == null) return 0f;
                if (capArea.id == cityArea.id) return 0f;

                float mult = 1f;
                try
                {
                    float dx = pCity.city_center.x - capital.city_center.x;
                    float dy = pCity.city_center.y - capital.city_center.y;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    mult = Mathf.Clamp(1f + dist / 250f * 0.3f, 1f, 1.6f);
                }
                catch { }

                return -REGION_PENALTY * pFactor * mult;
            }
            catch { return 0f; }
        }

        /// <summary>取城市所在的大区。</summary>
        internal static GeoRegion.Area AreaOf(City pCity)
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

        // ═══════════ 原有的其他因素 ═══════════

        /// <summary>
        /// 保留本体的其他因素（跳过人口因素，它被替换了）。
        ///
        /// 做法：直接遍历本体的 LoyaltyLibrary，跳过 population 资产。
        /// </summary>
        private static float OriginalFactorsExceptPopulation(City pCity)
        {
            float sum = 0f;

            try
            {
                Type libType = ZfzBridge.FindType("AssetManager");
                if (libType == null) return 0f;

                // loyalty_library 是静态字段
                FieldInfo fi = libType.GetField("loyalty_library",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (fi == null) return 0f;

                object lib = fi.GetValue(null);
                if (lib == null) return 0f;

                // 用 AssetLibrary 的 list 枚举
                var assets = GetAssetList(lib);
                if (assets == null) return 0f;

                foreach (object asset in assets)
                {
                    if (asset == null) continue;

                    // 跳过人口资产
                    string id = GetAssetId(asset);
                    if (id == "population") continue;

                    // 调用它的 calc 委托
                    int v = InvokeCalc(asset, pCity);
                    sum += v;
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("CityTier.OriginalFactors: " + e.Message);
            }

            return sum;
        }

        private static System.Collections.IList GetAssetList(object pLibrary)
        {
            try
            {
                Type t = pLibrary.GetType();
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                foreach (string n in new[] { "list", "_list", "assets", "_assets" })
                {
                    FieldInfo f = t.GetField(n, F);
                    if (f != null)
                    {
                        var v = f.GetValue(pLibrary) as System.Collections.IList;
                        if (v != null) return v;
                    }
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

        // ═══════════ 缓存与档案 ═══════════

        private static int GetKingdomPopulation(Kingdom pKingdom)
        {
            try
            {
                EnsureTotalCache();
                long kid = pKingdom.getID();
                int v;
                if (_kingdomPopCache.TryGetValue(kid, out v)) return v;
                v = pKingdom.getPopulationPeople();
                _kingdomPopCache[kid] = v;
                return v;
            }
            catch { return 0; }
        }

        private static int GetKingdomArmy(Kingdom pKingdom)
        {
            try
            {
                EnsureTotalCache();
                long kid = pKingdom.getID();
                int v;
                if (_kingdomArmyCache.TryGetValue(kid, out v)) return v;
                v = pKingdom.countTotalWarriors();
                _kingdomArmyCache[kid] = v;
                return v;
            }
            catch { return 0; }
        }

        /// <summary>每年刷新一次国家总量缓存与去年人口快照。</summary>
        private static void EnsureTotalCache()
        {
            int year = Date.getCurrentYear();
            if (year == _totalCacheYear) return;

            // 把上一轮的人口记为「去年人口」
            if (_totalCacheYear != int.MinValue)
            {
                _lastPopulation.Clear();
                foreach (var kv in _kingdomPopCache) _lastPopulation[kv.Key] = kv.Value;
                _popSnapshotYear = _totalCacheYear;
            }

            _kingdomPopCache.Clear();
            _kingdomArmyCache.Clear();
            _totalCacheYear = year;
        }

        /// <summary>统计国家最近 N 年的叛乱次数。</summary>
        private static int CountRecentRebellions(long pKingdomId, int pYear)
        {
            List<int> years;
            if (!_rebellionYears.TryGetValue(pKingdomId, out years)) return 0;

            int from = pYear - REBELLION_WINDOW;
            int count = 0;
            for (int i = years.Count - 1; i >= 0; i--)
            {
                if (years[i] >= from && years[i] <= pYear) count++;
                else if (years[i] < from) break;
            }
            return count;
        }

        // ═══════════ 公开接口 ═══════════

        /// <summary>
        /// 取城市档位（首都永远是直属）。
        ///
        /// 档位由 <see cref="CityNaturalization"/> 按归化度决定，
        /// 本类只负责读取。
        /// </summary>
        public static CityTier GetTier(City pCity)
        {
            return CityNaturalization.GetTier(pCity);
        }

        /// <summary>设置城市档位（供调试用）。</summary>
        public static void SetTier(City pCity, CityTier pTier)
        {
            if (pCity == null) return;
            CityNaturalization.ForceTier(pCity, pTier);
        }

        /// <summary>记录一次国家叛乱。</summary>
        public static void RecordRebellion(Kingdom pKingdom)
        {
            if (pKingdom == null) return;
            try
            {
                long kid = pKingdom.getID();
                List<int> years;
                if (!_rebellionYears.TryGetValue(kid, out years))
                {
                    years = new List<int>();
                    _rebellionYears[kid] = years;
                }
                years.Add(Date.getCurrentYear());
                ExtLog.Info($"CityTier: 记录 {pKingdom.name} 的叛乱（累计 {years.Count} 次）");
            }
            catch { }
        }

        /// <summary>记录太守的出生地（首次见到时）。</summary>
        public static void ObserveBirthplace(Actor pActor)
        {
            if (pActor == null || pActor.data == null) return;
            try
            {
                long id = pActor.getID();
                if (_birthCity.ContainsKey(id)) return;

                City home = pActor.city;
                if (home == null) return;

                _birthCity[id] = home.getID();
            }
            catch { }
        }

        /// <summary>启用/停用。</summary>
        public static void SetApplied(bool pApplied)
        {
            _applied = pApplied;
            ExtLog.Info("CityTier: " + (pApplied ? "已启用" : "已停用"));
        }

        public static bool Applied { get { return _applied; } }

        /// <summary>换世界时清理。</summary>
        // ═══════════ 供 UI 显示用的公开包装 ═══════════
        //
        // 忠诚度提示框需要逐项明细，这里把私有的计算函数暴露出来。
        // 只读，不改任何状态。

        internal static float OriginalFactorsForDisplay(City pCity)
            => pCity == null ? 0f : OriginalFactorsExceptPopulation(pCity);

        internal static float PopulationFactorForDisplay(City pCity, float pFactor)
            => pCity == null ? 0f : PopulationFactor(pCity, pFactor);

        internal static float ArmyFactorForDisplay(City pCity, float pFactor)
            => pCity == null ? 0f : ArmyFactor(pCity, pFactor);

        internal static float RecentRebellionForDisplay(City pCity)
            => pCity == null ? 0f : RecentRebellionFactor(pCity);

        internal static float LocalLeaderForDisplay(City pCity)
            => pCity == null ? 0f : LocalLeaderFactor(pCity);

        internal static float WarPopulationForDisplay(City pCity, float pFactor)
            => pCity == null ? 0f : WarPopulationFactor(pCity, pFactor);

        internal static float RegionPenaltyForDisplay(City pCity, float pFactor)
            => pCity == null ? 0f : RegionPenalty(pCity, pFactor);

        internal static float ScalePenaltyForDisplay(City pCity)
            => pCity == null ? 0f : ScalePenalty(pCity);
        public static void ResetWorld()
        {
            _birthCity.Clear();
            _rebellionYears.Clear();
            _lastPopulation.Clear();
            _kingdomPopCache.Clear();
            _kingdomArmyCache.Clear();
            _totalCacheYear = int.MinValue;
            Calls = 0;
        }
    }
}
