using System;
using System.Collections.Generic;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 2026-12-19 用户报「一个城市会建好几个风车和码头」：
    ///   一城至多 1 座风车、1 座码头（新建立即被 FarmSystem.WindmillBlockPrefix 拦下）。
    ///   本类只管存量：每年检查一次，每城多出来的风车/码头拆掉（风车优先留升级过的 *_1）。
    /// </summary>
    internal static class CityBuildingCapSystem
    {
        public static bool Enabled = true;
        private static int _diagYear = int.MinValue;

        public static void Tick(int pYear)
        {
            try
            {
                if (!Enabled || World.world == null || World.world.cities == null) return;
                if (pYear == _diagYear) return;
                _diagYear = pYear;
                var list = World.world.cities.list;
                if (list == null) return;
                int removedW = 0, removedD = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    City c = list[i];
                    if (c == null || c.data == null) continue;
                    try { if (!c.isAlive() || c.isRekt()) continue; } catch { continue; }
                    removedW += TrimType(c, "type_windmill", true);
                    // 2026-12-20 15:2x 用户定：码头数量限制放开 → 不再清存量码头（交回原版 limit_type=5）
                    // removedD += TrimType(c, "type_docks", true);
                }
                if (removedW + removedD > 0)
                    ExtLog.Info($"CityBuildingCap: 清存量 —— 拆多余风车 {removedW} 座、码头 {removedD} 座（一城上限 风车1/码头1）");
                try { RepairStaleKingdoms(); } catch { }
            }
            catch (Exception e) { ExtLog.Debug("CityBuildingCap.Tick: " + e.Message); }
        }

        /// <summary>
        /// 2026-12-20 报错修：建筑 kingdom 指向已注销王国（asset==null）→「Kingdom.getColor」NRE（小地图/渲染）。
        /// 每年扫一遍全部建筑：失效的改挂到所在城当前的王国（只修失效者；其它不动）。
        /// </summary>
        private static void RepairStaleKingdoms()
        {
            int fixedN = 0;
            try
            {
                if (World.world == null || World.world.buildings == null) return;
                foreach (Building b in World.world.buildings)
                {
                    if (b == null || b.data == null || b.asset == null) continue;
                    bool bad = false;
                    try { bad = b.kingdom == null || b.kingdom.asset == null || b.kingdom.data == null; } catch { bad = true; }
                    if (!bad) continue;
                    try
                    {
                        City c = b.city;
                        Kingdom ck = c != null ? c.kingdom : null;
                        if (ck != null && ck.asset != null && ck.data != null)
                        {
                            b.setKingdomCiv(ck);
                            fixedN++;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            if (fixedN > 0) ExtLog.Info($"CityBuildingCap: 修复 {fixedN} 座建筑的失效王国归属（改挂所在城王国）");
        }

        private static int TrimType(City pCity, string pType, bool pPreferUpgraded)
        {
            try
            {
                var bs = pCity.buildings;
                if (bs == null) return 0;
                List<Building> hits = new List<Building>();
                for (int i = 0; i < bs.Count; i++)
                {
                    Building b = bs[i];
                    if (b == null || b.asset == null || b.data == null) continue;
                    if (b.asset.type != pType) continue;
                    // 2026-12-20：只数活建筑 —— 废墟/移除中的不算（否则年年把废墟当「多出来的」再拆一遍、永远循环）
                    bool dead = false;
                    try { dead = b.isRuin() || b.isOnRemove() || b.isRemoved(); } catch { }
                    if (dead) continue;
                    hits.Add(b);
                }
                if (hits.Count <= 1) return 0;
                int keep = 0;
                if (pPreferUpgraded)
                {
                    // 2026-12-20：留升级过的那座（docks_human / windmill_human_1：asset.upgraded_from 非空）
                    for (int i = 0; i < hits.Count; i++)
                        if (!string.IsNullOrEmpty(hits[i].asset.upgraded_from)) { keep = i; break; }
                    if (keep == 0)
                    {
                        for (int i = 0; i < hits.Count; i++)
                            if ((hits[i].asset.id ?? "").EndsWith("_1", StringComparison.Ordinal)) { keep = i; break; }
                    }
                }
                int n = 0;
                for (int i = 0; i < hits.Count; i++)
                {
                    if (i == keep) continue;
                    try
                    {
                        // 2026-12-19 报错修：原版 startDestroyBuilding() 对 has_ruins_graphics 的建筑只 setState(Ruins)（不改 kingdom），
                        //   之后 Dispose → kingdom=null 建筑仍留在可见表 → BuildingManager.precalculateRenderDataParallel NRE。
                        //   照原版 MapAction 的规矩：有废墟图的走 startMakingRuins()（makeRuins → kingdom=ruins 野国），没有的才 startDestroyBuilding()。
                        bool ruins = false;
                        try { ruins = hits[i].asset.has_ruins_graphics && !hits[i].isUnderConstruction(); } catch { }
                        if (ruins) hits[i].startMakingRuins();
                        else hits[i].startDestroyBuilding();
                        n++;
                        try { if (hits[i].current_tile != null && hits[i].current_tile.zone != null) hits[i].current_tile.zone.setDirty(true); } catch { }
                    }
                    catch { }
                }
                if (n > 0)
                {
                    string kind = pType == "type_windmill" ? "风车" : "码头";
                    ExtLog.Info($"CityBuildingCap: [{pCity.name}] {kind} {hits.Count} 座 → 留 1 座，拆 {n} 座");
                }
                return n;
            }
            catch { return 0; }
        }
    }
}
