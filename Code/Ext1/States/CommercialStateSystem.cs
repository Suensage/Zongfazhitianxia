using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.Cities;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 需求20：商业国家（希腊城邦式）规则。
    ///
    /// ═══ 用户定的规则 ═══
    ///
    ///   ① 商业国家**城市上限固定为 1**（`Kingdom.getMaxCities()` → 1；AI 不再建城）
    ///   ② 武力占领导致超上限时：**放弃新占领的城市** → 变成**殖民地**（需求21）：
    ///        · 该城「新建国家」（原版 `City.makeOwnKingdom`）
    ///        · 新国 = **殖民地**（见 `ColonySystem.CreateColony`）：新城市/国家类型「殖民地」，
    ///          按当地情况分 农耕/游牧殖民地，与宗主国同盟 + 纳贡 + 25 年殖民期
    ///        · 迁走部分资源：X% = min(商业国军队人数, 50)，搬到商业国保留城（每种资源按 X%）
    ///   ③ 年度兜底：若商业国仍 >1 城（非占领途径拿到多余城市），
    ///      保留首都，其余城市逐个变成殖民地
    ///   ④ 殖民地最多 1 城；随宗主国参战占了第二城 → 转成宗主国的新殖民地
    ///
    /// ═══ 挂点 ═══
    ///
    ///   Kingdom.getMaxCities()  postfix  → 商业国返回 1
    ///   City.finishCapture(Kingdom) postfix → 占领完成即处理超限
    /// </summary>
    internal static class CommercialStateSystem
    {
        public static bool Enabled = true;

        /// <summary>商业国城市上限（固定 1）。</summary>
        public const int CITY_CAP = 1;
        /// <summary>迁走资源百分比上限（X = min(军队人数, 50)）。</summary>
        public const int MAX_MIGRATE_PERCENT = 50;

        public static int Conquests, Splits, Migrated, AllianceMade;
        public static int BlockedFoundings;

        private static bool _patched;
        private static int _year = int.MinValue;
        private static int _worldSeed = int.MinValue;

        public static void Reset()
        {
            _year = int.MinValue;
            _worldSeed = int.MinValue;
            Conquests = Splits = Migrated = AllianceMade = 0;
            BlockedFoundings = 0;
        }

        public static string Stat()
        {
            return $"占领超限 → 殖民地（{Conquests} 次，年度兜底 {Splits} 次，迁走资源 {Migrated}，拦建城 {BlockedFoundings}）；殖民地明细见 Colony.Stat()";
        }

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ① 商业国城市上限 = 1
            try
            {
                MethodInfo m = typeof(Kingdom).GetMethod("getMaxCities",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(CommercialStateSystem), nameof(MaxCitiesPostfix)));
                    ExtLog.Info("CommercialState: 已挂 Kingdom.getMaxCities（商业国城市上限 1）");
                }
                else ExtLog.Warn("CommercialState: 未找到 getMaxCities");
            }
            catch (Exception e) { ExtLog.Warn("CommercialState: getMaxCities 挂载失败 " + e.Message); }

            // ② 武力占领超限 → 放弃新城（建国 + 结盟 + 迁资源）
            try
            {
                MethodInfo m = typeof(City).GetMethod("finishCapture",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(CommercialStateSystem), nameof(FinishCapturePostfix)));
                    ExtLog.Info("CommercialState: 已挂 City.finishCapture（占领超限建国）");
                }
                else ExtLog.Warn("CommercialState: 未找到 finishCapture");
            }
            catch (Exception e) { ExtLog.Warn("CommercialState: finishCapture 挂载失败 " + e.Message); }

            // ④ 商业国 / 殖民地：AI 不主动建城
            //   （2026-12-15 核实：原版扩建行为 BehKingCheckNewCityFoundation / BehCheckBuildCity 都不查 getMaxCities，
            //    所以「上限 1」光靠 getMaxCities 拦不住 AI 自己建城）
            try
            {
                Type bt = ZongFaZhiExt.Farms.FarmSystem.FindGameType("BehKingCheckNewCityFoundation");
                MethodInfo m = bt != null ? bt.GetMethod("execute",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(CommercialStateSystem), nameof(BlockFoundCityPrefix)));
                    ExtLog.Info("CommercialState: 已挂 BehKingCheckNewCityFoundation（殖民地不主动建城；商业国可建城→据点）");
                }
                else ExtLog.Warn("CommercialState: 未找到 BehKingCheckNewCityFoundation");
            }
            catch (Exception e) { ExtLog.Warn("CommercialState: BehKingCheckNewCityFoundation 挂载失败 " + e.Message); }

            try
            {
                Type bt = ZongFaZhiExt.Farms.FarmSystem.FindGameType("BehCheckBuildCity");
                MethodInfo m = bt != null ? bt.GetMethod("execute",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(CommercialStateSystem), nameof(BlockFoundCityPrefix)));
                    ExtLog.Info("CommercialState: 已挂 BehCheckBuildCity（殖民地不主动建城；商业国可建城→据点）");
                }
                else ExtLog.Warn("CommercialState: 未找到 BehCheckBuildCity");
            }
            catch (Exception e) { ExtLog.Warn("CommercialState: BehCheckBuildCity 挂载失败 " + e.Message); }

            _patched = true;
        }

        // ═══════════ ⓪ 殖民地：不主动建城（商业国 2026-12-15 起可以建城 → 建据点）═══════════

        /// <summary>
        /// 原版两条「建新城」行为（国王扩建 / 平民拓殖）的前缀：**殖民地** → 不允许主动建城。
        /// 2026-12-15 用户定：**商业国也可以建城**（扩张建新城 → 2/3 概率据点；未中 1/3 → 正常城，
        ///   年度 Tick 会把它转成商业国的新殖民地）。商业国 1 城上限仍由「有效城（不含据点）」兜底。
        /// </summary>
        private static bool BlockFoundCityPrefix(Actor __0)
        {
            try
            {
                if (!Enabled || __0 == null) return true;
                Kingdom k = null;
                try { k = __0.kingdom; } catch { }
                if (k == null) return true;

                StateKind kind = StateKindSystem.GetKind(k);
                if (kind != StateKind.Colony) return true;   // 只有殖民地不允许主动建城

                BlockedFoundings++;
                if (BlockedFoundings <= 5 || (BlockedFoundings % 50) == 0)
                    ExtLog.Info($"CommercialState: [{k.name}] 是{StateKindSystem.Label(kind)}，不主动建城 → 拦截（累计 {BlockedFoundings}）");
                return false;
            }
            catch { return true; }
        }

        // ═══════════ ① 城市上限 ═══════════

        private static void MaxCitiesPostfix(Kingdom __instance, ref int __result)
        {
            try
            {
                if (!Enabled || __instance == null) return;

                // 殖民地国家：最多只能有 1 个城市（需求21）
                if (StateKindSystem.GetKind(__instance) == StateKind.Colony)
                {
                    if (__result > CITY_CAP) __result = CITY_CAP;
                    return;
                }

                if (StateKindSystem.GetKind(__instance) != StateKind.Commercial) return;
                // 用户 2026-12-15 定：只有「商业城市是首都」才强制 1 城上限
                if (!StateKindSystem.IsCommercialCapital(__instance)) return;
                if (__result > CITY_CAP) __result = CITY_CAP;
            }
            catch { }
        }

        // ═══════════ ② 占领超限 ═══════════

        private static void FinishCapturePostfix(City __instance, Kingdom __0)
        {
            try
            {
                if (!Enabled || __instance == null) return;

                City captured = __instance;

                Kingdom owner = null;
                try { owner = captured.kingdom; } catch { }
                if (owner == null) return;

                // 诊断（捕获 postfix 是否生效 / 为什么没建殖民地）
                try
                {
                    City ownCap = owner.capital;
                    ExtLog.Info($"ColonyDiag: finishCapture postfix —— [{captured.name}] 新主 [{owner.name}] kind={StateKindSystem.GetKind(owner)} " +
                                $"cap=[{(ownCap != null ? ownCap.name : "null")}] capKind={StateKindSystem.GetCityKind(ownCap)} " +
                                $"isCommCap={StateKindSystem.IsCommercialCapital(owner)} rawCities={CountCities(owner)}");
                }
                catch { }

                // 据点不计入城市数量：占了据点不算超限（商业国/殖民地保留该据点，不触发殖民地逻辑）
                if (StateKindSystem.GetCityKind(captured) == StateKind.Stronghold) return;

                // ── 殖民地（随宗主国参战）占了第二城 → 超出「最多 1 城」→ 转成宗主国的新殖民地 ──
                if (StateKindSystem.GetKind(owner) == StateKind.Colony)
                {
                    Kingdom suz = StateKindSystem.GetSuzerain(owner);
                    if (suz == null) return;

                    City suzHome = null;
                    try { suzHome = suz.capital; } catch { }
                    if (suzHome == null || suzHome == captured)
                    {
                        suzHome = FindHomeCity(suz, captured);
                    }
                    if (suzHome == null) return;

                    ColonySystem.CreateColony(suz, captured, suzHome, true);
                    return;
                }

                if (StateKindSystem.GetKind(owner) != StateKind.Commercial) return;
                // 只有「商业城市是首都」才强制 1 城上限
                if (!StateKindSystem.IsCommercialCapital(owner)) return;

                // 找商业国的保留城（排除刚占领的城）；cities 列表可能还没刷新，所以按「排除自己」找
                City home = FindHomeCity(owner, captured);
                if (home == null) return;

                // 需求21：占领 → 殖民地（原「建国 + 结盟当盟友」改成殖民地）
                ColonySystem.CreateColony(owner, captured, home, true);
            }
            catch (Exception e)
            {
                ExtLog.Debug("CommercialState.FinishCapturePostfix: " + e.Message);
            }
        }

        /// <summary>商业国里除 pExclude 外的保留城（优先首都，其次人口最多）。</summary>
        private static City FindHomeCity(Kingdom pOwner, City pExclude)
        {
            try
            {
                List<City> cs = pOwner.cities;
                if (cs != null)
                {
                    for (int i = 0; i < cs.Count; i++)
                    {
                        City c = cs[i];
                        if (c == null || c == pExclude) continue;
                        try { if (c.kingdom == pOwner) return c; } catch { }
                    }
                }

                City cap = null;
                try { cap = pOwner.capital; } catch { }
                if (cap != null && cap != pExclude) return cap;

                // 兜底：从世界城市里找同国且不是 pExclude 的
                List<Kingdom> ks = World.world.kingdoms.list;
                for (int ki = 0; ki < ks.Count; ki++)
                {
                    List<City> list = ks[ki].cities;
                    if (list == null) continue;
                    for (int ci = 0; ci < list.Count; ci++)
                    {
                        City c = list[ci];
                        if (c == null || c == pExclude) continue;
                        try { if (c.kingdom == pOwner) return c; } catch { }
                    }
                }
            }
            catch { }
            return null;
        }

        // ═══════════ ③ 年度兜底 ═══════════

        /// <summary>每年一次（在 StateKindSystem 年度刷新之前调用）：商业国若仍 >1 城 → 保留首都，其余拆邦。</summary>
        public static void Tick()
        {
            if (!Enabled) return;

            try
            {
                if (World.world == null || World.world.kingdoms == null) return;

                int seed = 0;
                try { seed = MapBox.current_world_seed_id; } catch { }
                if (seed != _worldSeed)
                {
                    _worldSeed = seed;
                    _year = int.MinValue;
                }

                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (year == _year) return;
                _year = year;

                List<Kingdom> ks = World.world.kingdoms.list;
                if (ks == null) return;

                for (int ki = 0; ki < ks.Count; ki++)
                {
                    Kingdom k = ks[ki];
                    if (k == null) continue;
                    try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }
                    if (StateKindSystem.GetKind(k) != StateKind.Commercial) continue;
                    // 只有「商业城市是首都」才强制 1 城上限
                    if (!StateKindSystem.IsCommercialCapital(k)) continue;

                    List<City> rawCities = k.cities;
                    if (rawCities == null) continue;

                    // 诊断：每年对「商业国」打一行
                    try
                    {
                        City dcap = k.capital;
                        ExtLog.Info($"ColonyDiag: Tick [{k.name}] isCommCap={StateKindSystem.IsCommercialCapital(k)} " +
                                    $"cap=[{(dcap != null ? dcap.name : "null")}] capKind={StateKindSystem.GetCityKind(dcap)} " +
                                    $"raw=[{CityNames(rawCities)}]");
                    }
                    catch { }

                    // ★ 只保留真正属于本国的城（kingdom.cities 可能是脏列表：刚拆出去的殖民地 / 刚占的城）
                    List<City> cs = new List<City>();
                    for (int i = 0; i < rawCities.Count; i++)
                    {
                        City c = rawCities[i];
                        if (c == null) continue;
                        try { if (c.isRekt() || !c.isAlive() || c.kingdom != k) continue; } catch { continue; }
                        if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue;   // 据点不计入城市数
                        cs.Add(c);
                    }
                    if (cs.Count <= 1) continue;

                    City keep = null;
                    try { keep = k.capital; } catch { }
                    if (keep == null || !cs.Contains(keep))
                    {
                        int bestPop = -1;
                        for (int i = 0; i < cs.Count; i++)
                        {
                            City c = cs[i];
                            if (c == null) continue;
                            int pop = 0;
                            try { pop = c.getPopulationPeople(); } catch { }
                            if (pop > bestPop) { bestPop = pop; keep = c; }
                        }
                    }
                    if (keep == null) continue;

                    List<City> victims = new List<City>();
                    for (int i = 0; i < cs.Count; i++)
                    {
                        City c = cs[i];
                        if (c != null && c != keep) victims.Add(c);
                    }

                    for (int i = 0; i < victims.Count; i++)
                    {
                        ColonySystem.CreateColony(k, victims[i], keep, false);
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("CommercialState.Tick: " + e.Message);
            }
        }

        private static int CountCities(Kingdom pK)
        {
            try { return pK.cities != null ? pK.cities.Count : -1; } catch { return -2; }
        }

        private static string CityNames(List<City> pCs)
        {
            if (pCs == null) return "null";
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < pCs.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(pCs[i] != null ? pCs[i].name : "null");
            }
            return sb.ToString();
        }

        // ═══════════ 资源迁移 ═══════════

        /// <summary>把 pFrom 每种资源的 pPercent% 搬到 pTo；返回实际搬走的数量合计。</summary>
        internal static int MovePercentResources(City pFrom, City pTo, int pPercent)
        {
            if (pFrom == null || pTo == null || pFrom == pTo) return 0;
            if (pPercent <= 0) return 0;

            int moved = 0;

            try
            {
                ResType[] types = new ResType[]
                {
                    ResType.Currency, ResType.Strategic, ResType.Ingredient,
                    ResType.Ingredient_Food, ResType.Food
                };

                var slots = pFrom.getTotalResourceSlots(types);
                if (slots == null) return 0;

                List<string> ids = new List<string>();
                List<int> amounts = new List<int>();
                foreach (CityStorageSlot s in slots)
                {
                    if (s == null) continue;
                    if (string.IsNullOrEmpty(s.id) || s.amount <= 0) continue;
                    if (ids.Contains(s.id)) continue;
                    ids.Add(s.id);
                    amounts.Add(s.amount);
                }

                for (int i = 0; i < ids.Count; i++)
                {
                    int amt = (int)Math.Floor(amounts[i] * (double)pPercent / 100.0);
                    if (amt <= 0) continue;
                    moved += MoveResource(pFrom, pTo, ids[i], amt);
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("CommercialState.MovePercentResources: " + e.Message);
            }

            return moved;
        }

        /// <summary>真实搬运资源（与 EconomySystem.MoveResource 同思路）。</summary>
        internal static int MoveResource(City pFrom, City pTo, string pResource, int pAmount)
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
                ExtLog.Debug("CommercialState.MoveResource: " + e.Message);
                return 0;
            }
        }
    }
}
