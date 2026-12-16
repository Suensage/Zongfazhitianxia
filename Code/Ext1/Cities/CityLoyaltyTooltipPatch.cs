using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 需求9：让「城市忠诚度」提示框显示我们自己的构成明细。
    ///
    /// ═══ 问题 ═══
    ///
    /// 原版 TooltipLibrary.showLoyalty 遍历 `LoyaltyCalculator.results`
    /// （一个 Dictionary&lt;LoyaltyAsset,int&gt;），那里面装的是**原版 29 个资产**
    /// 各自的贡献值。
    ///
    /// 我们已经接管了 LoyaltyCalculator.calculate()，返回的是自己的算法结果
    /// （人口/军队/叛乱/太守/战争/异大区/规模惩罚…），但 results 字典
    /// 仍是原版算的 → 提示框显示的和实际值对不上。
    ///
    /// ═══ 方案 ═══
    ///
    /// Postfix 拦截 showLoyalty，把提示框内容整段重写成我们的明细。
    ///
    /// 不用去改 results 字典（那要构造 LoyaltyAsset 实例，还得有本地化键，
    /// 改动面大且易崩）。直接重写文本更稳。
    /// ═══
    /// </summary>
    internal static class CityLoyaltyTooltipPatch
    {
        private static bool _patched;

        // 反射缓存
        private static FieldInfo _fiStatsDesc;
        private static FieldInfo _fiStatsValues;
        private static MethodInfo _miAddLineIntText;
        private static MethodInfo _miAddLineBreak;

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            try
            {
                Type tTip = CityTierSystem.FindGameType("TooltipLibrary");
                if (tTip == null) { ExtLog.Warn("LoyaltyTip: 未找到 TooltipLibrary"); return; }

                MethodInfo m = tTip.GetMethod("showLoyalty",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m == null) { ExtLog.Warn("LoyaltyTip: 未找到 showLoyalty"); return; }

                pHarmony.Patch(m,
                    postfix: new HarmonyMethod(typeof(CityLoyaltyTooltipPatch), nameof(Postfix)));

                _patched = true;
                ExtLog.Info("LoyaltyTip: 已挂 TooltipLibrary.showLoyalty（显示自定义忠诚度构成）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("LoyaltyTip: 挂载失败 " + e.Message);
            }
        }

        /// <summary>
        /// showLoyalty 之后：把明细整段替换成我们的。
        /// </summary>
        private static void Postfix(object __0, object __2)
        {
            try
            {
                object tooltip = __0;
                object data = __2;
                if (tooltip == null || data == null) return;

                // 取 data.city
                City city = GetCity(data);
                if (city == null) return;

                EnsureReflection(tooltip);

                // 清空原版明细
                ClearExisting(tooltip);

                // 写入我们的明细
                WriteBreakdown(tooltip, city);
            }
            catch (Exception e)
            {
                ExtLog.Debug("LoyaltyTip.Postfix: " + e.Message);
            }
        }

        // ═══════════ 取城市 ═══════════

        private static City GetCity(object pTooltipData)
        {
            try
            {
                FieldInfo f = pTooltipData.GetType().GetField("city",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f != null ? f.GetValue(pTooltipData) as City : null;
            }
            catch { return null; }
        }

        // ═══════════ 反射准备 ═══════════

        private static void EnsureReflection(object pTooltip)
        {
            if (_fiStatsDesc != null) return;

            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            Type t = pTooltip.GetType();

            _fiStatsDesc = t.GetField("stats_description", F);
            _fiStatsValues = t.GetField("stats_values", F);

            _miAddLineBreak = t.GetMethod("addLineBreak", F,
                null, new Type[0], null);

            _miAddLineIntText = t.GetMethod("addLineIntText", F, null,
                new[] { typeof(string), typeof(int), typeof(string), typeof(bool) }, null);
        }

        // ═══════════ 清空原版明细 ═══════════

        /// <summary>
        /// 原版在 stats_description / stats_values 里追加了 29 个资产行。
        /// 这里把它们整段清掉，换成我们的。
        /// </summary>
        private static void ClearExisting(object pTooltip)
        {
            try
            {
                var desc = _fiStatsDesc?.GetValue(pTooltip) as UnityEngine.UI.Text;
                var vals = _fiStatsValues?.GetValue(pTooltip) as UnityEngine.UI.Text;

                if (desc != null) desc.text = string.Empty;
                if (vals != null) vals.text = string.Empty;
            }
            catch { }
        }

        // ═══════════ 写我们的明细 ═══════════

        private static void WriteBreakdown(object pTooltip, City pCity)
        {
            var sbDesc = new System.Text.StringBuilder();
            var sbVals = new System.Text.StringBuilder();

            Action<string, int> add = (label, v) =>
            {
                if (v == 0) return;                     // 0 值不显示，保持简洁
                sbDesc.Append(label).Append('\n');
                sbVals.Append(v > 0 ? "+" + v : v.ToString()).Append('\n');
            };

            // ① 原版因素（去掉人口，因为被替换了）
            int original = Mathf.RoundToInt(CityTierSystem.OriginalFactorsForDisplay(pCity));
            add("其他（地理/文化/血缘）", original);

            // ② 人口因素
            CityTier tier = CityNaturalization.GetTier(pCity);
            float f = CityTierSystem.TierFactor(tier);
            int pop = Mathf.RoundToInt(CityTierSystem.PopulationFactorForDisplay(pCity, f));
            add("人口规模", pop);

            // ③ 军队
            int army = Mathf.RoundToInt(CityTierSystem.ArmyFactorForDisplay(pCity, f));
            add("驻军", army);

            // ④ 近期叛乱
            int reb = Mathf.RoundToInt(CityTierSystem.RecentRebellionForDisplay(pCity));
            add("近期叛乱", reb);

            // ⑤ 太守身份
            int leader = Mathf.RoundToInt(CityTierSystem.LocalLeaderForDisplay(pCity));
            add("太守本城人", leader);

            // ⑥ 战争人口损失
            int war = Mathf.RoundToInt(CityTierSystem.WarPopulationForDisplay(pCity, f));
            add("战争损益", war);

            // ⑦ 异大区
            int region = Mathf.RoundToInt(CityTierSystem.RegionPenaltyForDisplay(pCity, f));
            add("与首都不同大区", region);

            // ⑧ 规模惩罚
            int scale = Mathf.RoundToInt(CityTierSystem.ScalePenaltyForDisplay(pCity));
            add("国家规模", scale);

            // ⑨ 超出城池上限（每超一座 -10）
            int overCap = Mathf.RoundToInt(CityTierSystem.OverCapPenaltyForDisplay(pCity));
            add("超出城池上限", overCap);

            // ⑩ 直属核心加成（直属城在完整公式之上还有一笔固定正值，
            //    不列出来各项相加就对不上最终数值）
            if (tier == CityTier.Direct)
                add("直属核心", Mathf.RoundToInt(CityTierSystem.DIRECT_LOYALTY_BONUS));

            // 写回
            try
            {
                var desc = _fiStatsDesc?.GetValue(pTooltip) as UnityEngine.UI.Text;
                var vals = _fiStatsValues?.GetValue(pTooltip) as UnityEngine.UI.Text;

                if (desc != null) desc.text = sbDesc.ToString();
                if (vals != null) vals.text = sbVals.ToString();

                // 末尾补空行（与原版一致）
                _miAddLineBreak?.Invoke(pTooltip, null);
            }
            catch { }
        }
    }
}
