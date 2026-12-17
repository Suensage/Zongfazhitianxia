using System;
using System.Reflection;
using HarmonyLib;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 金矿（mine）一城上限 1 → 2（2026-12-18）。
    ///
    /// 原版「一城能建几座同类建筑」= `City.getLimitOfBuildingsType(BuildOrder)` 返回 `BuildOrder.limit_type`；
    /// `CityBehBuild.canUseBuildAsset`：`city.countBuildingsType(asset.type) >= 该上限` → 不许再建。
    /// 这里在 `getLimitOfBuildingsType` 后置：若订单建筑是矿（asset.id 含 "mine" 且不是 mineral_* 矿脉本体）
    ///   → 上限至少 2（原值 1 → 2）。不动其它建筑。
    /// 首次触达打一行：`MineCap: [mine] 一城上限 1 → 2（type=…；当前此城 N 座）`
    /// → 下局看日志即可确认「原版是否 limit_type=1」以及是否真能建第 2 座。
    /// 注：还需城里有 ≥2 处可采矿脉（本局全世界 `mineral_gold` 仅 1 处，矿脉会随原版 mineral 生长慢慢长）。
    /// </summary>
    internal static class GoldMineCapSystem
    {
        public const int MINE_CAP = 2;
        public static bool Enabled = true;
        private static bool _patched;
        private static bool _logged;

        public static void Install(Harmony pHarmony)
        {
            if (_patched || pHarmony == null) return;
            try
            {
                MethodInfo m = typeof(City).GetMethod("getLimitOfBuildingsType",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { typeof(BuildOrder) }, null);
                if (m == null)
                {
                    ExtLog.Warn("MineCap: 未找到 City.getLimitOfBuildingsType(BuildOrder)");
                    return;
                }
                pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(GoldMineCapSystem), nameof(LimitPostfix)));
                _patched = true;
                ExtLog.Info("MineCap: 已挂 City.getLimitOfBuildingsType（金矿/矿一城上限 → 2）");
            }
            catch (Exception e) { ExtLog.Warn("MineCap: 挂载失败 " + e.Message); }
        }

        private static bool IsMineAsset(BuildingAsset a)
        {
            if (a == null) return false;
            string id = a.id ?? string.Empty;
            if (id.StartsWith("mineral_", StringComparison.OrdinalIgnoreCase)) return false;   // 矿脉本体（不可建）
            return id.IndexOf("mine", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int _diagYear = int.MinValue;

        /// <summary>每年一行 MineDiag：mine 建筑数 / 单城最多 / mineral_gold 矿脉数 / 上限。</summary>
        public static void Tick(int pYear)
        {
            try
            {
                if (!Enabled || World.world == null || World.world.cities == null) return;
                if (pYear == _diagYear) return;
                _diagYear = pYear;

                int mines = 0, veins = 0, maxPerCity = 0;
                string maxCity = "";
                var list = World.world.cities.list;
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        City c = list[i];
                        if (c == null || c.data == null) continue;
                        try { if (!c.isAlive()) continue; } catch { continue; }
                        int n = 0;
                        try
                        {
                            var bs = c.buildings;
                            if (bs != null)
                                for (int j = 0; j < bs.Count; j++)
                                {
                                    Building b = bs[j];
                                    if (b == null || b.asset == null) continue;
                                    if (b.asset.id == "mine") n++;
                                }
                        }
                        catch { }
                        mines += n;
                        if (n > maxPerCity) { maxPerCity = n; maxCity = c.name; }
                    }
                }
                try
                {
                    var occ = World.world.buildings.occupied_buildings;
                    if (occ != null)
                        foreach (Building b in occ)
                        {
                            if (b == null || b.asset == null) continue;
                            if (b.asset.id == "mineral_gold") veins++;
                        }
                }
                catch { }
                ExtLog.Info($"MineDiag: {pYear} 年 —— mine {mines} 座（单城最多 [{maxCity}] {maxPerCity} 座）；mineral_gold 矿脉 {veins} 处；一城上限 {MINE_CAP}");
            }
            catch (Exception e) { SafetyGuard.Fail("金矿上限", e); }
        }

        private static void LimitPostfix(City __instance, BuildOrder __0, ref int __result)
        {
            try
            {
                if (!Enabled || __instance == null || __0 == null) return;
                BuildingAsset a = null;
                try { a = __0.getBuildingAsset(__instance, null); } catch { a = null; }
                if (!IsMineAsset(a)) return;

                int old = __result;
                if (__result < MINE_CAP) __result = MINE_CAP;

                if (!_logged)
                {
                    _logged = true;
                    int have = 0;
                    try { if (a.type != null) have = __instance.countBuildingsType(a.type, false); } catch { }
                    ExtLog.Info($"MineCap: [{a.id}] 一城上限 {old} → {__result}（type={a.type ?? "?"}；当前此城 {have} 座）");
                }
            }
            catch (Exception e) { SafetyGuard.Fail("金矿上限", e); }
        }
    }
}
