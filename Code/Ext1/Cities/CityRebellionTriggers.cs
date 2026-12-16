using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 需求10：叛乱的三个判定时机。
    ///
    /// ═══ 时机（用户指定）═══
    ///
    ///   ① 每年一次         —— 接在年度刷新里
    ///   ② 新王即位         —— 挂 SuccessionEffects.Commit 的 Postfix
    ///   ③ 更换太守         —— 挂 City.setLeader 的 Postfix
    ///
    /// ═══ 为什么不挂在叛乱系统内部 ═══
    ///
    /// 原版只有「即位」一个触发点（SuccessionEffects.CheckAccessionRebellion），
    /// 而且带「一次门」——每个任期只判定一次。
    ///
    /// 我们要的是「多次机会」，所以由扩展侧主动调 RebellionPlanner.Build，
    /// 不经过原版的 CheckAccessionRebellion（那里有一次门）。
    /// ═══
    /// </summary>
    internal static class CityRebellionTriggers
    {
        private static bool _patched;

        // 诊断
        public static int AccessionChecks, LeaderChecks;

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ── 时机②：新王即位 ──
            try
            {
                Type t = ZfzBridge.FindType("Chinese_Name.lineage.SuccessionEffects");
                if (t != null)
                {
                    MethodInfo m = t.GetMethod("Commit",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                    if (m != null)
                    {
                        pHarmony.Patch(m,
                            postfix: new HarmonyMethod(typeof(CityRebellionTriggers), nameof(AfterCommit)));
                        ExtLog.Info("RebellionTriggers: 已挂 SuccessionEffects.Commit（即位判定）");
                    }
                    else ExtLog.Warn("RebellionTriggers: 未找到 SuccessionEffects.Commit");
                }
            }
            catch (Exception e) { ExtLog.Warn("RebellionTriggers: Commit 挂载失败 " + e.Message); }

            // ── 时机③：更换太守 ──
            try
            {
                MethodInfo m = typeof(City).GetMethod("setLeader",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m,
                        postfix: new HarmonyMethod(typeof(CityRebellionTriggers), nameof(AfterSetLeader)));
                    ExtLog.Info("RebellionTriggers: 已挂 City.setLeader（换太守判定）");
                }
                else ExtLog.Warn("RebellionTriggers: 未找到 City.setLeader");
            }
            catch (Exception e) { ExtLog.Warn("RebellionTriggers: setLeader 挂载失败 " + e.Message); }

            _patched = true;
        }

        // ═══════════ 时机②：即位 ═══════════

        /// <summary>
        /// SuccessionEffects.Commit(Kingdom, KingdomSuccessionRequest, ...) 的 Postfix。
        ///
        /// 新王即位后做一次叛乱判定。
        /// </summary>
        private static void AfterCommit(Kingdom __0)
        {
            try
            {
                if (__0 == null) return;

                AccessionChecks++;

                if (ExtLog.Verbose)
                    ExtLog.Debug($"RebellionTriggers: {__0.name} 新王即位，触发叛乱判定");

                CityRebellionSystem.OnAccession(__0);

                // 同时检查该国的都尉叛乱
                City c = null;
                try { c = __0.capital; } catch { }
                // 不限于首都：遍历该国所有城市
                try
                {
                    var cities = __0.cities;
                    if (cities != null)
                    {
                        for (int i = 0; i < cities.Count; i++)
                            MilitaryOfficerRebellion.CheckCity(cities[i], "新王即位");
                    }
                }
                catch { }
            }
            catch (Exception e)
            {
                ExtLog.Debug("RebellionTriggers.AfterCommit: " + e.Message);
            }
        }

        // ═══════════ 时机③：换太守 ═══════════

        /// <summary>
        /// City.setLeader(Actor, bool) 的 Postfix。
        ///
        /// 注意：setLeader 有两个提前 return（城主为空、城主就是国王），
        /// 那些情况不会真正换人，但这里无法区分，一律判定也无害
        /// （判定本身会看城池当前状态）。
        /// </summary>
        private static void AfterSetLeader(City __instance)
        {
            try
            {
                if (__instance == null || __instance.data == null) return;

                // 只在「有实际太守」时判定，减少无谓开销
                Actor leader = null;
                try { leader = __instance.leader; } catch { }
                if (leader == null || leader.data == null) return;

                LeaderChecks++;

                CityRebellionSystem.OnLeaderChanged(__instance);

                // 都尉叛乱判定
                MilitaryOfficerRebellion.CheckCity(__instance, "换太守");
            }
            catch (Exception e)
            {
                ExtLog.Debug("RebellionTriggers.AfterSetLeader: " + e.Message);
            }
        }

        public static void Reset()
        {
            AccessionChecks = LeaderChecks = 0;
        }
    }
}
