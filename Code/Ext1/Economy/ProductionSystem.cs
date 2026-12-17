using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ai.behaviours;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Economy
{
    /// <summary>
    /// B1（2026-12-18）：城市加工按「预期利润」选择生产 + 原料可替换（按相对价格选最便宜的可用替代）。
    ///
    /// 挂 `CityBehProduceResources.execute` prefix（接管原版加工逻辑）：
    ///   · 配方 = `city.getActorAsset().production`（按城市主种族：人 bread/pie；精灵 bread/jam/sushi/cider；
    ///     兽人 bread/burger/tea；矮人 bread/ale；非资源项如 cast_shield/rite_of_shattered_earth 自动跳过）
    ///   · 利润 = 产物现价 − Σ(原料现价 × 用量)；现价 = EconomySystem.CurrentPrice（基准 × 库存/目标）
    ///   · 利润 < 0 且城市不缺粮 → 不生产（按利润选择）；缺粮（食物 < 人口×1）时食物配方即使亏本也生产（保命优先）
    ///   · 原料替代：肉↔鱼、浆果↔沙漠莓、草药↔蘑菇 —— 选该城最便宜的可用替代（"配方可替换原料"）
    ///   · 产量目标沿用原版：target = 人口/10 + 1；库存 < produce_min → produce_min；库存 > maximum → 跳过
    ///   · 异常/未动手 → 回退原版 execute（安全）
    ///
    /// 日志：`Production: [城] 做 bread ×N（利润 +1/件）`（每年最多 16 条）
    /// </summary>
    internal static class ProductionSystem
    {
        public static bool Enabled = true;

        // 原料替代组（第一项 = 原配方原料；其余为可替换项）
        private static readonly Dictionary<string, string[]> Substitutes = new Dictionary<string, string[]>
        {
            { "meat", new[] { "meat", "fish" } },              // 肉 ↔ 鱼（肉派可用鱼）
            { "berries", new[] { "berries", "desert_berries" } }, // 浆果 ↔ 沙漠莓（果酱/苹果酒）
            { "herbs", new[] { "herbs", "mushrooms" } },       // 草药 ↔ 蘑菇（果酱/茶/汉堡）
        };

        // 食物类配方（缺粮时可亏本生产）
        private static readonly HashSet<string> FoodRecipes = new HashSet<string>
        {
            "bread", "sushi", "jam", "cider", "ale", "burger", "pie", "tea"
        };

        public static int Produced, Skipped, Substituted;
        private static int _logCount, _logYear;

        public static void Reset()
        {
            Produced = Skipped = Substituted = 0;
            _logCount = 0;
            _logYear = int.MinValue;
        }

        public static void Install(Harmony pHarmony)
        {
            if (!Enabled || pHarmony == null) return;
            try
            {
                MethodInfo m = typeof(ai.behaviours.CityBehProduceResources).GetMethod("execute",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m == null)
                {
                    ExtLog.Warn("Production: 未找到 CityBehProduceResources.execute");
                    return;
                }
                pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(ProductionSystem), nameof(ExecutePrefix)));
                ExtLog.Info("Production: 已挂 CityBehProduceResources.execute（B1 按利润生产 + 原料替代）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("Production: 挂载失败 " + e.Message);
            }
        }

        public static string Stat()
        {
            return $"加工 {Produced} 件（亏本跳过 {Skipped}，替代原料 {Substituted}）";
        }

        // ═══════════ prefix ═══════════

        private static bool ExecutePrefix(City __0, ref BehResult __result)
        {
            if (!Enabled || __0 == null) return true;

            bool touched = false;
            try
            {
                City city = __0;

                ActorAsset aa = null;
                try { aa = city.getActorAsset(); } catch { }
                string[] recipes = aa != null ? aa.production : null;
                if (recipes == null || recipes.Length == 0)
                {
                    __result = BehResult.Stop;
                    return false;
                }

                int pop = 0;
                try { pop = city.getPopulationPeople(); } catch { }
                int foodStock = 0;
                try { foodStock = city.countFoodTotal(); } catch { foodStock = 0; }
                // 「缺粮」= 食物 < 人口×1（约 1 单位/人；正常年份城市目标 3/人 → 远高于此）
                // 缺粮时食物配方即使亏本也生产（保命优先）；否则按利润选择
                bool hungry = foodStock < pop;

                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (year != _logYear) { _logYear = year; _logCount = 0; }

                // ① 评分：每个配方 → 利润 & 能否生产（最便宜可用替代原料）
                List<string> order = new List<string>();
                List<int> profitOf = new List<int>();
                for (int i = 0; i < recipes.Length; i++)
                {
                    string rid = recipes[i];
                    if (string.IsNullOrEmpty(rid)) continue;
                    ResourceAsset res = null;
                    try { res = AssetManager.resources.get(rid); } catch { res = null; }
                    if (res == null) continue;
                    int profit, subs;
                    if (!Evaluate(city, res, out profit, out subs)) continue;
                    order.Add(rid);
                    profitOf.Add(profit);
                }
                if (order.Count == 0)
                {
                    __result = BehResult.Stop;
                    return false;
                }

                // ② 按利润降序（同利润保持原配方顺序）
                for (int i = 1; i < order.Count; i++)
                {
                    string r = order[i];
                    int pv = profitOf[i];
                    int j = i - 1;
                    while (j >= 0 && profitOf[j] < pv)
                    {
                        order[j + 1] = order[j];
                        profitOf[j + 1] = profitOf[j];
                        j--;
                    }
                    order[j + 1] = r;
                    profitOf[j + 1] = pv;
                }

                // ③ 逐配方生产
                for (int oi = 0; oi < order.Count; oi++)
                {
                    string rid = order[oi];
                    ResourceAsset res = null;
                    try { res = AssetManager.resources.get(rid); } catch { res = null; }
                    if (res == null) continue;

                    int profit = profitOf[oi];
                    bool isFood = FoodRecipes.Contains(rid);
                    if (profit < 0 && !(hungry && isFood)) { Skipped++; continue; }

                    int stock = 0;
                    try { stock = city.getResourcesAmount(rid); } catch { stock = 0; }
                    int max = res.maximum;
                    if (max <= 0) max = 9999;
                    if (stock > max) continue;

                    int target = pop / 10 + 1;
                    if (stock < res.produce_min) target = res.produce_min;
                    if (target <= 0) target = 1;

                    int made = 0;
                    int guard = 0;
                    while (made < target && guard++ < target + 4)
                    {
                        int now = 0;
                        try { now = city.getResourcesAmount(rid); } catch { now = 0; }
                        if (now >= max) break;
                        bool subUsed;
                        if (!ProduceOne(city, res, out subUsed)) break;
                        made++;
                        Produced++;
                        if (subUsed) Substituted++;
                        touched = true;
                    }

                    if (made > 0 && _logCount < 16)
                    {
                        _logCount++;
                        string subNote = DescribeSubs(city, res);
                        // 注意：C# 自定义格式里 "+" 是字面量 → 负数会显示 "-+2"，这里手工拼符号
                        string pTxt = profit > 0 ? "+" + profit : profit.ToString();
                        ExtLog.Info($"Production: [{city.name}] 做 {rid} ×{made}（利润 {pTxt}/件{(string.IsNullOrEmpty(subNote) ? "" : "；" + subNote)}{(profit < 0 ? "，缺粮保底" : "")}）");
                    }
                }

                __result = BehResult.Continue;
                return false;
            }
            catch (Exception e)
            {
                ExtLog.Debug("Production.ExecutePrefix: " + e.Message);
                if (!touched) return true;          // 还没动手 → 回退原版
                __result = BehResult.Stop;
                return false;
            }
        }

        private static string CnName(string pId)
        {
            switch (pId)
            {
                case "meat": return "肉";
                case "fish": return "鱼";
                case "berries": return "浆果";
                case "desert_berries": return "沙漠莓";
                case "herbs": return "草药";
                case "mushrooms": return "蘑菇";
            }
            return pId;
        }

        /// <summary>日志用：本城当前会用的替代原料（如 "鱼代肉、蘑菇代草药"）。</summary>
        private static string DescribeSubs(City pCity, ResourceAsset pRes)
        {
            try
            {
                string[] ings = pRes.ingredients;
                if (ings == null || ings.Length == 0) return "";
                int amt = pRes.ingredients_amount;
                if (amt <= 0) amt = 1;
                string s = "";
                for (int i = 0; i < ings.Length; i++)
                {
                    string pick;
                    int subs;
                    if (!PickIngredient(pCity, ings[i], amt, out pick, out subs)) continue;
                    if (subs > 0 && pick != ings[i])
                    {
                        if (s.Length > 0) s += "、";
                        s += CnName(pick) + "代" + CnName(ings[i]);
                    }
                }
                return s;
            }
            catch { return ""; }
        }

        // ═══════════ 利润评估 ═══════════

        private static bool Evaluate(City pCity, ResourceAsset pRes, out int pProfit, out int pSubs)
        {
            pProfit = 0;
            pSubs = 0;
            string[] ings = pRes.ingredients;
            if (ings == null || ings.Length == 0) return false;
            int amt = pRes.ingredients_amount;
            if (amt <= 0) amt = 1;

            int cost = 0;
            for (int i = 0; i < ings.Length; i++)
            {
                string pick;
                int subs;
                if (!PickIngredient(pCity, ings[i], amt, out pick, out subs)) return false;
                cost += EconomySystem.CurrentPrice(pCity, pick) * amt;
                pSubs += subs;
            }
            int outPrice = EconomySystem.CurrentPrice(pCity, pRes.id);
            pProfit = outPrice - cost;
            return true;
        }

        /// <summary>选该城最便宜的「有库存的」可替代原料；返回 false = 无可用原料。</summary>
        private static bool PickIngredient(City pCity, string pIng, int pAmt, out string pPick, out int pSubs)
        {
            pPick = pIng;
            pSubs = 0;

            string[] alts;
            if (!Substitutes.TryGetValue(pIng, out alts) || alts == null || alts.Length == 0)
                return HasStock(pCity, pIng, pAmt);

            int bestPrice = int.MaxValue;
            string best = null;
            int bestIdx = 0;
            for (int i = 0; i < alts.Length; i++)
            {
                string a = alts[i];
                if (!HasStock(pCity, a, pAmt)) continue;
                int pr = EconomySystem.CurrentPrice(pCity, a);
                if (best == null || pr < bestPrice)
                {
                    best = a;
                    bestPrice = pr;
                    bestIdx = i;
                }
            }
            if (best == null) return false;
            pPick = best;
            pSubs = bestIdx == 0 ? 0 : 1;
            return true;
        }

        private static bool HasStock(City pCity, string pRes, int pAmt)
        {
            int s = 0;
            try { s = pCity.getResourcesAmount(pRes); } catch { s = 0; }
            return s >= pAmt;
        }

        /// <summary>按配方做 1 件（原料按最便宜替代选；入仓失败回滚）。</summary>
        private static bool ProduceOne(City pCity, ResourceAsset pRes, out bool pSubUsed)
        {
            pSubUsed = false;
            string[] ings = pRes.ingredients;
            if (ings == null || ings.Length == 0) return false;
            int amt = pRes.ingredients_amount;
            if (amt <= 0) amt = 1;

            List<string> picks = new List<string>();
            for (int i = 0; i < ings.Length; i++)
            {
                string pick;
                int subs;
                if (!PickIngredient(pCity, ings[i], amt, out pick, out subs)) return false;
                picks.Add(pick);
                if (subs > 0) pSubUsed = true;
            }

            for (int i = 0; i < picks.Count; i++)
            {
                try { pCity.takeResource(picks[i], amt); } catch { }
            }

            int added = 0;
            try { added = pCity.addResourcesToRandomStockpile(pRes.id, 1); } catch { added = 0; }
            if (added <= 0)
            {
                // 入仓失败 → 原料退回，避免凭空损失
                for (int i = 0; i < picks.Count; i++)
                {
                    try { pCity.addResourcesToRandomStockpile(picks[i], amt); } catch { }
                }
                return false;
            }
            return true;
        }
    }
}
