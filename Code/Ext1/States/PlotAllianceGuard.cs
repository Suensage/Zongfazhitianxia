using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 原版 Plot.save 直接读 target_alliance.data.id，只判了对象是否为 null，没判 data。
    /// 联盟一经 dissolveAlliance → removeObject 就 setAlive(false) 并延迟 Dispose；
    /// 尚存情节仍持有旧引用时，下一次自动存档会在 Plot.save 抛 NullReferenceException。
    /// 2026-12-25：在联盟真正解散前，取消以它为目标的活跃情节并清空引用（不改原版 DLL）。
    /// </summary>
    internal static class PlotAllianceGuard
    {
        public static bool Enabled = true;
        public static int ClearedPlots, CancelledPlots, Errors;
        private static bool _patched;

        public static void Install(Harmony pHarmony)
        {
            if (_patched || pHarmony == null) return;
            try
            {
                MethodInfo m = AccessTools.Method(typeof(AllianceManager), "dissolveAlliance", new[] { typeof(Alliance) });
                if (m == null)
                {
                    ExtLog.Warn("PlotAllianceGuard: 未找到 AllianceManager.dissolveAlliance");
                    return;
                }
                pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(PlotAllianceGuard), nameof(BeforeAllianceDissolve)));
                _patched = true;
                ExtLog.Info("PlotAllianceGuard: 已挂 AllianceManager.dissolveAlliance（解散前解除情节的失效联盟引用，防自动存档 NRE）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("PlotAllianceGuard: 挂载失败 " + e.Message);
            }
        }

        /// <summary>
        /// Prefix：先收齐命中的情节再处理，避免遍历时变动情节列表。
        /// finishPlot 只改状态、不立即移除；置空引用后，即便本帧立刻自动存档，Plot.save 也会安全写 -1。
        /// </summary>
        private static void BeforeAllianceDissolve(Alliance pAlliance)
        {
            if (!Enabled || pAlliance == null) return;
            try
            {
                if (World.world == null || World.world.plots == null) return;
                List<Plot> hits = null;
                foreach (Plot plot in World.world.plots)
                {
                    if (plot == null || plot.data == null) continue;
                    bool targetsThisAlliance = false;
                    try { targetsThisAlliance = ReferenceEquals(plot.target_alliance, pAlliance); } catch { }
                    if (!targetsThisAlliance) continue;
                    if (hits == null) hits = new List<Plot>();
                    hits.Add(plot);
                }
                if (hits == null || hits.Count == 0) return;

                int cancelled = 0;
                for (int i = 0; i < hits.Count; i++)
                {
                    Plot plot = hits[i];
                    if (plot == null) continue;
                    try
                    {
                        if (plot.isActive())
                        {
                            World.world.plots.cancelPlot(plot);
                            cancelled++;
                        }
                    }
                    catch (Exception e)
                    {
                        Errors++;
                        ExtLog.Warn("PlotAllianceGuard: 取消联盟目标情节异常 " + e.GetType().Name + ": " + e.Message);
                    }
                    try { plot.target_alliance = null; } catch (Exception e) { Errors++; ExtLog.Warn("PlotAllianceGuard: 置空联盟目标异常 " + e.Message); }
                    ClearedPlots++;
                }
                CancelledPlots += cancelled;
                string aname = "?";
                try { aname = pAlliance.name ?? "?"; } catch { }
                ExtLog.Info($"PlotAllianceGuard: [{aname}] 解散前清理情节 {hits.Count} 个（取消活跃 {cancelled}）；避免存档持有已释放联盟");
            }
            catch (Exception e)
            {
                Errors++;
                ExtLog.Warn("PlotAllianceGuard: 解散前清理异常 " + e.GetType().Name + ": " + e.Message);
            }
        }
    }
}
