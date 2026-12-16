using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 需求3：修复宗法制人口统计漏人（国史显示 0 人口）。
    ///
    /// ═══════════ 根因（由存档3 数据实测确认）═══════════
    ///
    /// 存档3 的 reign 快照呈现明显规律：
    ///     reignCities=0, reignPop=0, reignWorldPop=68    ← 异常批次
    ///     reignCities=4, reignPop=609, reignWorldPop=7877 ← 正常批次
    ///
    /// 「68」是稳点：所有异常记录的世界人口都是 68，说明这是
    /// 世界尚未完整加载 / 刚换图时读到的哨兵值，不是真实人口。
    ///
    /// 调用链：
    ///   LineageLedger 即位快照 L4945
    ///     → ReadRealmStats → SafePopulation(k, out known)
    ///         → k.getPopulationPeople()   ← 此时返回 0 或抛异常
    ///     → reignPopulation = snapPopulation < 0 ? 0 : snapPopulation
    ///
    /// 游戏侧 getPopulationPeople 的缺陷：
    ///   if (!_has_boats) return units.Count;
    ///   if (cityPop + boats == units.Count) return cityPop;
    ///   foreach (var a in getUnits()) if (!a.asset.is_boat) count++;
    /// 只要某个 actor.asset == null（正在死亡、尚未初始化）就会 NRE → 被 catch 吞掉。
    ///
    /// ═══════════ 修复策略 ═══════════
    ///
    /// 拦截 SafePopulation，在原实现给出的数「明显不可信」时用安全遍历兜底：
    ///   - pKnown == false              （原实现抛过异常）
    ///   - result == 0 但王国实有单位   （原实现的退化分支算错）
    ///   - result > 0 但远小于实有单位  （例如只数到城市内人口、漏了城外的）
    ///
    /// 安全遍历逐项判空，绝不抛异常，是游戏实现的等价修复。
    /// </summary>
    internal static class PopulationFixPatch
    {
        private static bool _patched;

        // 诊断
        public static int Fixed, Checked, Unreliable;

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            Type ledger = ZfzBridge.FindType("Chinese_Name.debug.LineageLedger");
            if (ledger == null)
            {
                ExtLog.Warn("PopulationFix: 未找到 LineageLedger");
                return;
            }

            MethodInfo target = ZfzBridge.FindMethod(ledger, "SafePopulation", 2);
            if (target == null)
            {
                ExtLog.Warn("PopulationFix: 未找到 SafePopulation");
                return;
            }

            try
            {
                pHarmony.Patch(target,
                    postfix: new HarmonyMethod(typeof(PopulationFixPatch), nameof(Postfix)));
                _patched = true;
                ExtLog.Info("PopulationFix: 已挂载 LineageLedger.SafePopulation");
            }
            catch (Exception e)
            {
                ExtLog.Warn("PopulationFix: 挂载失败 " + e.Message);
            }
        }

        /// <summary>
        /// 后缀。__0 = Kingdom，__1 = out bool pKnown（Harmony 以 ref 注入），__result = 返回值。
        /// </summary>
        private static void Postfix(Kingdom __0, ref bool __1, ref int __result)
        {
            try
            {
                Kingdom kingdom = __0;
                if (kingdom == null) return;

                Checked++;

                // 数一遍"应该有多少人"（不抛异常）
                int actual = SafeCountUnits(kingdom);

                // 原实现不可信的三类情况
                bool untrusted = false;
                string why = null;

                if (!__1)
                {
                    untrusted = true;
                    why = "原实现异常";
                }
                else if (__result <= 0 && actual > 0)
                {
                    untrusted = true;
                    why = $"原实现读出0但实有{actual}";
                }
                else if (__result > 0 && actual > 0 && __result < actual / 2)
                {
                    // 原实现只数到城市内人口，漏掉大量城外单位（过半才触发，避免误伤）
                    untrusted = true;
                    why = $"原实现{__result}远少于实有{actual}";
                }

                if (!untrusted) return;

                Unreliable++;

                if (actual > 0)
                {
                    int original = __result;
                    __result = actual;
                    __1 = true;
                    Fixed++;
                    if (ExtLog.Verbose)
                    {
                        ExtLog.Debug($"PopulationFix: 王国[{SafeName(kingdom)}] {why} → 修正为 {actual}");
                    }
                }
                else if (!__1)
                {
                    // 确实没人：给出确定结论 0，避免下游把 -1 当作可考
                    __result = 0;
                    __1 = true;
                    if (ExtLog.Verbose)
                    {
                        ExtLog.Debug($"PopulationFix: 王国[{SafeName(kingdom)}] 确认无人 → 0");
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("PopulationFix.Postfix 异常（保持原值）: " + e.Message);
            }
        }

        /// <summary>
        /// 安全人口计数：逐项判空，绝不抛异常。
        /// 口径与游戏 getPopulationPeople 的最终分支一致：排除船只。
        /// </summary>
        private static int SafeCountUnits(Kingdom pKingdom)
        {
            if (pKingdom == null) return 0;
            try
            {
                IEnumerable<Actor> units = pKingdom.getUnits();
                if (units == null) return 0;

                int count = 0;
                foreach (Actor actor in units)
                {
                    if (actor == null) continue;
                    if (actor.data == null) continue;
                    if (actor.asset == null) continue;   // ← 原版 NRE 源头
                    if (actor.asset.is_boat) continue;
                    count++;
                }
                return count;
            }
            catch
            {
                return 0;
            }
        }

        private static string SafeName(Kingdom pKingdom)
        {
            try { return pKingdom.name ?? "?"; } catch { return "?"; }
        }
    }
}
