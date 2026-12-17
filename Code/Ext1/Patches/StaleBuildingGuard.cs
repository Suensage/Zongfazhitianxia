using System;
using System.Reflection;
using HarmonyLib;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 2026-12-18 报错修：防「data==null 的残留建筑」进入 zone 建筑集合。
    ///
    /// 症状（22:47 局 201 年）：NullReferenceException @ CoreSystemObject&lt;TData&gt;.getID
    ///   ← ChunkObjectContainer.addBuilding(Building)
    ///   ← SimObjectsZones.checkBuildings() ← SimObjectsZones.recalc() ← MapBox.updateSimulation。
    /// 诱因：明国最后一座普通城（吴兴镇）被夺 → 只剩 临安据点 → StrongholdSystem.CleanOrphanStronghold
    ///   直接 World.world.cities.removeObject(pCity)（没拆建筑）→ 据点建筑 data=null 仍留在 zone 里 →
    ///   下一 tick checkBuildings 读 pBuilding.getID() → NRE。
    /// 根因另修：CleanOrphanStronghold 移除前先 startDestroyBuilding 拆建筑（同 AbandonStronghold / 游牧弃城）。
    /// 本守卫：prefix addBuilding，pBuilding 或 pBuilding.data 为空 → 跳过（返回 false），防同类残留建筑再炸。
    /// </summary>
    internal static class StaleBuildingGuard
    {
        private static int _skipped;
        public static int Skipped { get { return _skipped; } }

        public static void Install(Harmony pHarmony)
        {
            try
            {
                Type t = typeof(Building).Assembly.GetType("ChunkObjectContainer");
                if (t == null) { ExtLog.Warn("StaleBuildingGuard: 未找到 ChunkObjectContainer"); return; }
                MethodInfo m = t.GetMethod("addBuilding", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m == null) { ExtLog.Warn("StaleBuildingGuard: 未找到 addBuilding"); return; }
                pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(StaleBuildingGuard), nameof(Prefix)));
                ExtLog.Info("StaleBuildingGuard: 已挂 ChunkObjectContainer.addBuilding（data==null 的残留建筑跳过，防 SimObjectsZones NRE）");
            }
            catch (Exception e) { ExtLog.Warn("StaleBuildingGuard: " + e.Message); }
        }

        private static bool Prefix(Building __0)
        {
            try
            {
                if (__0 != null && __0.data != null) return true;
                _skipped++;
                if (_skipped <= 5) ExtLog.Warn("StaleBuildingGuard: 跳过 data==null 的残留建筑（累计 " + _skipped + "）");
                return false;
            }
            catch { return true; }
        }
    }
}
