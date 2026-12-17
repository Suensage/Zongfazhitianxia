using System;
using System.Reflection;
using HarmonyLib;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.States;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 官道网络（2026-12-17）：接管原版道路衰减（WorldBehaviourActions.updateRoadDecay）。
    ///
    /// 原版：只有「有城 + 城有文化 + 文化带 roads」的 zone 才有 50% 豁免；
    /// 无 roads 文化的城、荒野里的路都会随机烂掉 → 官道（尤其无 roads 文化的城与跨荒野段）保不住。
    ///
    /// 改版（RoadNetworkSystem.DecayTick）：有城的 zone 内路一律保护；荒野里只拆
    /// 「不与任何城辖区路网连通」的孤立路。玩家地形工具/拆建筑仍可主动拆路。
    /// </summary>
    internal static class RoadDecayPatch
    {
        public static void Install(Harmony pHarmony)
        {
            try
            {
                MethodInfo m = typeof(WorldBehaviourActions).GetMethod("updateRoadDecay",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (m == null)
                {
                    ExtLog.Warn("RoadDecayPatch: 未找到 WorldBehaviourActions.updateRoadDecay");
                    return;
                }
                pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(RoadDecayPatch), nameof(Prefix)));
                ExtLog.Info("RoadDecayPatch: 已接管道路衰减（城内路与连通官道不烂，孤立路照旧衰减）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("RoadDecayPatch.Install: " + e.Message);
            }
        }

        private static bool Prefix()
        {
            if (!RoadNetworkSystem.Enabled || !RoadNetworkSystem.ProtectDecay) return true;
            try { RoadNetworkSystem.DecayTick(); } catch { }
            return false;   // 跳过原版 updateRoadDecay
        }
    }

    /// <summary>
    /// 官道网络（2026-12-17）：修路工上限 1 → 2 名/城。
    ///
    /// 原版 CityBehCheckCitizenTasks.execute 调
    ///   addToJob(road_builder, jobs, 1, tasks.roads(=1), 1)
    /// → pTaskAmountMax=1、pJobMax=1，每城最多 1 名修路工；因 pJobMax 写死 1，
    /// 只改 countRoads 不够。这里在 addToJob 前缀里放宽（仅在队列有待修路时）。
    /// </summary>
    internal static class RoadBuilderPatch
    {
        public static void Install(Harmony pHarmony)
        {
            try
            {
                MethodInfo m = AccessTools.Method(typeof(ai.behaviours.CityBehCheckCitizenTasks), "addToJob");
                if (m == null)
                {
                    ExtLog.Warn("RoadBuilderPatch: 未找到 CityBehCheckCitizenTasks.addToJob");
                    return;
                }
                pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(RoadBuilderPatch), nameof(Prefix)));
                ExtLog.Info("RoadBuilderPatch: 已挂 addToJob（修路工上限放宽到 " + RoadNetworkSystem.RoadBuildersPerCity + " 名/城）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("RoadBuilderPatch.Install: " + e.Message);
            }
        }

        /// <summary>
        /// addToJob(CitizenJobAsset pJobAsset, CitizenJobs pJobsContainer, int pAdd,
        ///          int pTaskAmountMax, int pJobMax) → __0 = pJobAsset, __3 = pTaskAmountMax, __4 = pJobMax。
        /// </summary>
        private static void Prefix(CitizenJobAsset __0, ref int __3, ref int __4)
        {
            if (!RoadNetworkSystem.Enabled) return;
            if (__0 == null) return;

            string id = null;
            try { id = __0.id; } catch { }
            if (id != "road_builder") return;
            if (__3 <= 0) return;   // 没有待修路（原版 addToJob 也会直接返回）

            int n = RoadNetworkSystem.RoadBuildersPerCity;
            if (n <= 1) return;
            if (__3 < n) __3 = n;
            if (__4 > 0 && __4 < n) __4 = n;
        }
    }
}
