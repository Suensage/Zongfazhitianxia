using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.Economy;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 2026-12-18 二期：建筑 / 道路 年度维护。
    ///
    /// 规则：
    ///   · 每城每年维护费 = Σ 建筑费率 + 本城道路格数 × ROAD_FEE_PER_TILE。
    ///   · 粮抵（同军费口径，1 粮 = 1 gold，留 人口×1.0 口粮；排除据点；wheat→meat→fish→bread 扣）上限 FOOD_COVER_MAX=90%。
    ///   · 余下金币：城金（留 GOLD_KEEP=5）→ 所属国国库 → 仍不足 = shortfall。
    ///   · shortfall>0：按优先级从低到高失修（house 最先、stockpile 永不失修）→ data["ext1_maint_bad"]=1 + setState(Ruins)（灰、不可用）。
    ///   · 次年足额付清 → 失修建筑 setState(Normal) 恢复。
    ///   · 道路：城市欠费时 → 该城名下道路（辖区路 + 最近城认领的荒野官道）每年拆 ROAD_DECAY_RATIO → 路网断 → 运输损耗回升。
    ///   · Building.isUsable postfix：_badSet 里的建筑一律不可用（原版 isRuin 已覆盖；这是保险）。
    /// 日志：`MaintDiag: N 年 —— 建筑 a 座/需 b gold + 路 c 格/d gold = 需 e；实付 粮 f + 金 g（欠 h）；失修 i（新 j、修复 k）；路拆 l 格`
    /// </summary>
    internal static class MaintenanceSystem
    {
        public static bool Enabled = true;

        // ── 费率（金/座/年）──
        public const float FEE_HOUSE = 0.10f;
        public const float FEE_STOCKPILE = 0.50f;
        public const float FEE_HALL = 1.00f;
        public const float FEE_STATUE = 0.50f;
        public const float FEE_DOCKS = 1.00f;
        public const float FEE_MINE = 1.50f;
        public const float FEE_WINDMILL = 1.00f;
        public const float FEE_TOWER = 1.00f;
        public const float FEE_WELL = 0.20f;
        public const float FEE_MIL = 1.00f;
        public const float FEE_SMALL = 0.10f;

        public const float ROAD_FEE_PER_TILE = 0.005f;   // 2026-12-18 21:13 验收后：0.02→0.005（穷世界付费不起）
        public const float ROAD_FEE_CAP_PER_CITY = 2.0f; // 每城路费上限 8→2
        /// <summary>建筑费率总缩放：2026-12-18 21:13 验收后 1→0.25（原费率把总金 86 的穷世界直接压死）。</summary>
        public const float FEE_SCALE = 0.25f;
        public const float FOOD_COVER_MAX = 0.90f;
        public const int GOLD_KEEP = 10;   // 2026-12-18 21:13：5→10（别再抽到工资线 HouseholdKeepGold=10 以下 → 工资停→人口崩）
        public const float FOOD_KEEP_PER_POP = 1.0f;
        public const float ROAD_DECAY_RATIO = 0.15f;

        public const string KeyBad = "ext1_maint_bad";
        public const string KeyOwe = "ext1_maint_owe";        // 连续欠费年数

        // ── 2026-12-18 半夜修：报错后的缓释 ──
        public const int MAINT_START_YEAR = 20;          // 前 20 年免维护（初期没钱）
        public const int OWE_GRACE_YEARS = 2;            // 连续欠费第 2 年起才失修（首次只记欠）
        public const int HOUSE_BREAK_MIN_OWE = 3;        // 住宅：连续欠费 3 年起才失修
        public const float MAX_BREAK_RATIO = 0.25f;      // 每年新失修 ≤ 该城收费建筑 25%（至少 1 座）

        // 年结果（供 EconDiag / 验收）
        public static int LastNeed, LastPaidGold, LastPaidFood, LastShortfall, LastBroken, LastRepaired, LastRoadTiles, LastRoadDecayed, LastChargeBuildings;

        // 累计
        public static int NeedTotal, PaidGoldTotal, PaidFoodTotal, BrokenTotal, RepairedTotal, RoadDecayedTotal;

        private static readonly HashSet<Building> _badSet = new HashSet<Building>();
        private static bool _installed;
        private static int _year = int.MinValue;

        public static void Reset()
        {
            _badSet.Clear();
            _year = int.MinValue;
            LastNeed = LastPaidGold = LastPaidFood = LastShortfall = LastBroken = LastRepaired = LastRoadTiles = LastRoadDecayed = LastChargeBuildings = 0;
            NeedTotal = PaidGoldTotal = PaidFoodTotal = BrokenTotal = RepairedTotal = RoadDecayedTotal = 0;
        }

        public static void Install(Harmony pHarmony)
        {
            if (_installed || pHarmony == null) return;
            try
            {
                MethodInfo m = typeof(Building).GetMethod("isUsable", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(MaintenanceSystem), nameof(UsablePostfix)));
                    ExtLog.Info("Maint: 已挂 Building.isUsable（失修建筑 → 不可用）");
                }
                else ExtLog.Warn("Maint: 未找到 Building.isUsable");
            }
            catch (Exception e) { ExtLog.Warn("Maint: isUsable 挂载失败 " + e.Message); }
            _installed = true;
        }

        private static void UsablePostfix(Building __instance, ref bool __result)
        {
            if (!__result || __instance == null || _badSet.Count == 0) return;
            try { if (_badSet.Contains(__instance)) __result = false; } catch { }
        }

        // ═══════════ 费率/优先级 ═══════════

        /// <summary>返回 (费率, 优先级)；优先级越小越重要（先保）。未知/豁免 → (0, -1)。</summary>
        private static bool FeeOf(string id, out float pFee, out int pPrio)
        {
            pFee = 0f; pPrio = -1;
            if (string.IsNullOrEmpty(id)) return false;
            if (id == "stockpile") { pFee = FEE_STOCKPILE; pPrio = 0; return true; }        // 仓库永不判失修
            if (id.StartsWith("hall_human")) { pFee = FEE_HALL; pPrio = 10; return true; }
            if (id == "mine") { pFee = FEE_MINE; pPrio = 20; return true; }
            if (id.StartsWith("windmill")) { pFee = FEE_WINDMILL; pPrio = 25; return true; }
            if (id.StartsWith("docks") || id.StartsWith("fishing_docks")) { pFee = FEE_DOCKS; pPrio = 30; return true; }
            if (id.StartsWith("watch_tower")) { pFee = FEE_TOWER; pPrio = 35; return true; }
            if (id == "well") { pFee = FEE_WELL; pPrio = 40; return true; }
            if (id == "training_dummy" || id.StartsWith("barracks")) { pFee = FEE_MIL; pPrio = 45; return true; }
            if (id == "statue") { pFee = FEE_STATUE; pPrio = 50; return true; }
            if (id == "bonfire" || id.StartsWith("tent") || id == "beehive") { pFee = FEE_SMALL; pPrio = 60; return true; }
            if (id.StartsWith("house_human")) { pFee = FEE_HOUSE; pPrio = 70; return true; }
            return false;   // wheat/经济作物/矿脉/未知 → 不收费、不失修
        }

        private static bool IsRoadTile(WorldTile t)
        {
            try { return t != null && t.Type != null && t.Type.road; } catch { return false; }
        }

        private static float Dist(City a, City b)
        {
            try { return Vector2.Distance(a.city_center, b.city_center); } catch { return float.MaxValue; }
        }

        // ═══════════ 年度 ═══════════

        public static void AnnualTick(int pYear)
        {
            if (!Enabled) return;
            if (_year == pYear) return;
            _year = pYear;

            LastNeed = LastPaidGold = LastPaidFood = LastShortfall = LastBroken = LastRepaired = LastRoadTiles = LastRoadDecayed = LastChargeBuildings = 0;
            try
            {
                if (World.world == null || World.world.cities == null) return;
                var cities = World.world.cities.list;
                if (cities == null || cities.Count == 0) return;

                // 0) 重建失修集合（读档/上一年遗留）
                _badSet.Clear();
                for (int i = 0; i < cities.Count; i++)
                {
                    City c = cities[i];
                    if (c == null || c.data == null) continue;
                    var bs0 = c.buildings;
                    if (bs0 == null) continue;
                    for (int j = 0; j < bs0.Count; j++)
                    {
                        Building b = bs0[j];
                        if (b == null || b.data == null) continue;
                        int bad = 0; try { b.data.get(KeyBad, out bad, 0); } catch { bad = 0; }
                        if (bad > 0) _badSet.Add(b);
                    }
                }

                // 1) 道路格 → 归属城（辖区城；荒野官道归最近城）
                Dictionary<long, List<WorldTile>> roadByCity = null;
                try { roadByCity = CollectRoads(cities); } catch { roadByCity = null; }

                int logs = 0;
                for (int ci = 0; ci < cities.Count; ci++)
                {
                    City c = cities[ci];
                    if (c == null || c.data == null) continue;
                    try
                    {
                        if (c.isRekt() || !c.isAlive()) continue;
                        Kingdom k = null; try { k = c.kingdom; } catch { k = null; }
                        if (k == null) continue;
                        if (pYear < MAINT_START_YEAR) continue;

                        // 2) 建筑费 + 优先级
                        List<Building> bs = c.buildings;
                        if (bs == null) continue;
                        var charged = new List<Building>();     // 需维护的建筑
                        var fees = new Dictionary<Building, float>();
                        var prios = new Dictionary<Building, int>();
                        float buildFee = 0f;
                        for (int j = 0; j < bs.Count; j++)
                        {
                            Building b = bs[j];
                            if (b == null || b.asset == null || b.data == null) continue;
                            float fee; int prio;
                            if (!FeeOf(b.asset.id, out fee, out prio)) continue;
                            fee *= FEE_SCALE;
                            if (fee <= 0f) continue;
                            charged.Add(b); fees[b] = fee; prios[b] = prio; buildFee += fee;
                        }
                        if (charged.Count == 0 && (roadByCity == null || !roadByCity.ContainsKey(c.getID()))) continue;

                        // 3) 道路费
                        int roadTiles = 0;
                        if (roadByCity != null)
                        {
                            List<WorldTile> rl;
                            if (roadByCity.TryGetValue(c.getID(), out rl) && rl != null) roadTiles = rl.Count;
                        }
                        float roadFee = Math.Min(roadTiles * ROAD_FEE_PER_TILE, ROAD_FEE_CAP_PER_CITY);
                        float needF = buildFee + roadFee;
                        int need = (int)Math.Ceiling(needF);
                        if (need <= 0) continue;

                        LastChargeBuildings += charged.Count;
                        LastRoadTiles += roadTiles;

                        // 4) 粮抵（余粮 = countFoodTotal − ceil(pop×1.0)；≤90% 费用）
                        int pop = 0; try { pop = c.getPopulationPeople(); } catch { pop = 0; }
                        int stock = 0; try { stock = c.countFoodTotal(); } catch { stock = 0; }
                        int reserve = (int)Math.Ceiling(pop * (double)FOOD_KEEP_PER_POP);
                        int surplus = stock - reserve; if (surplus < 0) surplus = 0;
                        int foodCap = (int)Math.Floor(need * (double)FOOD_COVER_MAX / Math.Max(0.01f, 1.0f));
                        int foodUse = Math.Min(surplus, foodCap);
                        int foodTaken = foodUse > 0 ? TakeCityFood(c, foodUse) : 0;

                        // 5) 金：城金（留 5）→ 国库
                        int goldNeed = need - foodTaken; if (goldNeed < 0) goldNeed = 0;
                        int goldPaid = 0;
                        if (goldNeed > 0)
                        {
                            int before = 0; try { before = c.getResourcesAmount("gold"); } catch { before = 0; }
                            int fromCity = Math.Min(Math.Max(0, before - GOLD_KEEP), goldNeed);
                            if (fromCity > 0)
                            {
                                try { c.takeResource("gold", fromCity); } catch { fromCity = 0; }
                                int after = 0; try { after = c.getResourcesAmount("gold"); } catch { after = before; }
                                int moved = before - after; if (moved < fromCity) fromCity = moved;
                                goldPaid += Math.Max(0, fromCity);
                            }
                            int rem = goldNeed - goldPaid;
                            if (rem > 0)
                            {
                                int fromTr = 0;
                                try { fromTr = EconomySystem.TakeTreasury(k, rem); } catch { fromTr = 0; }
                                goldPaid += fromTr;
                            }
                        }
                        int paid = foodTaken + goldPaid;
                        int shortfall = need - paid; if (shortfall < 0) shortfall = 0;

                        LastNeed += need;
                        LastPaidGold += goldPaid;
                        LastPaidFood += foodTaken;
                        LastShortfall += shortfall;

                        // 6) 判定失修/恢复
                        int newBroken = 0, restored = 0;
                        int owe = 0; try { c.data.get(KeyOwe, out owe, 0); } catch { owe = 0; }
                        if (shortfall <= 0)
                        {
                            owe = 0; try { c.data.set(KeyOwe, 0); } catch { }
                            for (int j = 0; j < charged.Count; j++)
                            {
                                Building b = charged[j];
                                if (_badSet.Contains(b))
                                {
                                    try { b.data.set(KeyBad, 0); } catch { }
                                    _badSet.Remove(b);
                                    restored++;
                                }
                            }
                        }
                        else
                        {
                            owe++;
                            try { c.data.set(KeyOwe, owe); } catch { }
                            if (owe >= OWE_GRACE_YEARS)
                            {
                                // 按优先级（小=先保）排序；到预算用完为止；stockpile 永远保
                                charged.Sort(delegate (Building a2, Building b2) { return prios[a2].CompareTo(prios[b2]); });
                                float cum = 0f;
                                var wouldBreak = new List<Building>();
                                for (int j = 0; j < charged.Count; j++)
                                {
                                    Building b = charged[j];
                                    float f = fees[b];
                                    bool keep = (prios[b] == 0) || (cum + f <= paid + 0.0001f);
                                    if (keep) { cum += f; continue; }
                                    if (prios[b] == 70 && owe < HOUSE_BREAK_MIN_OWE) continue;   // 住宅宽限更久
                                    wouldBreak.Add(b);
                                }
                                int maxBreak = Math.Max(1, (int)Math.Ceiling(charged.Count * (double)MAX_BREAK_RATIO));
                                int brokeNow = 0;
                                for (int j = 0; j < wouldBreak.Count; j++)
                                {
                                    Building b = wouldBreak[j];
                                    if (_badSet.Contains(b)) continue;
                                    if (brokeNow >= maxBreak) break;
                                    try { b.data.set(KeyBad, 1); } catch { }
                                    _badSet.Add(b);
                                    brokeNow++;
                                }
                                newBroken = brokeNow;
                                // 预算够到的、原先失修 → 恢复
                                for (int j = 0; j < charged.Count; j++)
                                {
                                    Building b = charged[j];
                                    if (!_badSet.Contains(b)) continue;
                                    if (wouldBreak.Contains(b)) continue;
                                    try { b.data.set(KeyBad, 0); } catch { }
                                    _badSet.Remove(b);
                                    restored++;
                                }
                            }
                        }
                        LastBroken += newBroken;
                        LastRepaired += restored;

                        // 7) 道路失修：欠费 → 该城名下道路每年拆 ROAD_DECAY_RATIO
                        int decayed = 0;   // 2026-12-18 半夜修：拆路（MapAction.decreaseTile）撤掉，道路失修暂缓
                        LastRoadDecayed += decayed;

                        if (shortfall > 0 || newBroken > 0 || restored > 0)
                        {
                            if (logs < 8)
                            {
                                logs++;
                                ExtLog.Info($"Maint: [{c.name}] 需 {need} gold（建筑 {charged.Count} 座 {buildFee:0.#} + 路 {roadTiles} 格 {roadFee:0.#}）→ 粮抵 {foodTaken} + 金 {goldPaid}（城金/国库）→ 欠 {shortfall}；失修 {newBroken} 座、修复 {restored} 座；拆路 {decayed} 格");
                            }
                        }
                    }
                    catch (Exception ce) { ExtLog.Debug("Maint.city: " + ce.Message); }
                }

                NeedTotal += LastNeed; PaidGoldTotal += LastPaidGold; PaidFoodTotal += LastPaidFood;
                BrokenTotal += LastBroken; RepairedTotal += LastRepaired; RoadDecayedTotal += LastRoadDecayed;

                ExtLog.Info($"MaintDiag: {pYear} 年 —— 建筑 {LastChargeBuildings} 座、路 {LastRoadTiles} 格；需 {LastNeed} gold；实付 粮抵 {LastPaidFood} + 金 {LastPaidGold}（欠 {LastShortfall}）；失修 {LastBroken}（累计 {BrokenTotal}）、修复 {LastRepaired}；拆路 {LastRoadDecayed} 格；当前失修 {_badSet.Count} 座");
            }
            catch (Exception e)
            {
                ExtLog.Debug("Maint.AnnualTick: " + e.Message);
            }
        }

        /// <summary>从单城余粮扣粮（wheat→meat→fish→bread），最多 pMax；返回实扣。</summary>
        private static int TakeCityFood(City c, int pMax)
        {
            if (c == null || pMax <= 0) return 0;
            int budget = pMax, taken = 0;
            string[] foods = { "wheat", "meat", "fish", "bread" };
            for (int j = 0; j < foods.Length && budget > 0; j++)
            {
                int have = 0; try { have = c.getResourcesAmount(foods[j]); } catch { have = 0; }
                if (have <= 0) continue;
                int take = Math.Min(have, budget);
                if (take <= 0) continue;
                try { c.takeResource(foods[j], take); } catch { continue; }
                budget -= take; taken += take;
            }
            return taken;
        }

        /// <summary>扫一遍所有 zone 的 road 格 → 归属城（辖区城；荒野路归最近城）。</summary>
        private static Dictionary<long, List<WorldTile>> CollectRoads(List<City> pCities)
        {
            var dict = new Dictionary<long, List<WorldTile>>();
            try
            {
                var zc = World.world.zone_calculator;
                if (zc == null || zc.zones == null) return dict;
                var zones = zc.zones;
                for (int zi = 0; zi < zones.Count; zi++)
                {
                    TileZone z = zones[zi];
                    if (z == null || z.tiles == null) continue;
                    City owner = null;
                    try { owner = z.city; } catch { owner = null; }
                    for (int ti = 0; ti < z.tiles.Length; ti++)
                    {
                        WorldTile t = z.tiles[ti];
                        if (!IsRoadTile(t)) continue;
                        City c = owner;
                        if (c == null || c.data == null)
                        {
                            // 荒野路：归最近城
                            float best = float.MaxValue;
                            for (int k = 0; k < pCities.Count; k++)
                            {
                                City cc = pCities[k];
                                if (cc == null || cc.data == null) continue;
                                float d = float.MaxValue;
                                try
                                {
                                    float dx = cc.city_center.x - t.x;
                                    float dy = cc.city_center.y - t.y;
                                    d = dx * dx + dy * dy;
                                }
                                catch { d = float.MaxValue; }
                                if (d < best) { best = d; c = cc; }
                            }
                        }
                        if (c == null) continue;
                        long cid = c.getID();
                        List<WorldTile> lst;
                        if (!dict.TryGetValue(cid, out lst)) { lst = new List<WorldTile>(); dict[cid] = lst; }
                        lst.Add(t);
                    }
                }
            }
            catch { }
            return dict;
        }
    }
}
