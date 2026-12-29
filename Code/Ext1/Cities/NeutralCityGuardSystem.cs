using System;
using System.Collections.Generic;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 2026-12-19 报错修：无主普通城兜底清理。
    ///
    /// 现象（新局 105 年）：蒋国末城「襄阳」人口归零 → 原版把城置无主（city.kingdom == null），
    ///   但 345 座建筑仍在；小地图 BuildingMapIcon.getColor 读 city.kingdom → NullReferenceException
    ///   每帧刷屏（MapBox.updateDirtyTile → Building.getColorForMinimap → BuildingMapIcon.getColor）。
    ///   城一直挂着不清，蒋国随后国除。
    ///
    /// 处理：城无主（或王国已失效）持续 ≥ 120 帧（约 2 秒，避开攻城/易主瞬时空窗）且城内已无活人：
    ///   ① 逐格拆建筑（startDestroyBuilding，同 无主据点 2026-12-18 的修法，避免 building.data=null 残留）
    ///   ② World.world.cities.removeObject 移除空城。
    /// 城内仍有活人的无主城不动（只由 NeutralCityMinimapPatch 兜住小地图取色）。
    /// </summary>
    internal static class NeutralCityGuardSystem
    {
        private const int GRACE_FRAMES = 120;
        private static readonly Dictionary<long, int> _firstSeen = new Dictionary<long, int>();
        public static int CleanedEmpty;

        public static void FrameTick()
        {
            try
            {
                if (World.world == null || World.world.cities == null) return;
                if ((Time.frameCount & 3) != 0) return;
                int now = Time.frameCount;
                List<City> cs = World.world.cities.list;
                if (cs == null || cs.Count == 0) return;

                for (int i = cs.Count - 1; i >= 0; i--)
                {
                    City c = cs[i];
                    if (c == null || c.data == null) continue;

                    Kingdom k = null;
                    try { k = c.kingdom; } catch { k = null; }
                    bool orphan = k == null || k.data == null;
                    if (!orphan)
                    {
                        try { orphan = !k.exists || !k.isAlive() || k.isRekt(); } catch { orphan = true; }
                    }

                    long id = c.getID();
                    if (!orphan)
                    {
                        _firstSeen.Remove(id);
                        continue;
                    }
                    int since;
                    if (!_firstSeen.TryGetValue(id, out since)) { _firstSeen[id] = now; continue; }
                    if (now - since < GRACE_FRAMES) continue;

                    int alive = 0;
                    try
                    {
                        foreach (Actor a in c.getUnits())
                        {
                            if (a == null || a.data == null || a.asset == null) continue;
                            if (a.asset.is_boat) continue;
                            if (a.isAlive()) alive++;
                        }
                    }
                    catch { }
                    if (alive > 0) continue;

                    string nm = "";
                    try { nm = c.name ?? "?"; } catch { }
                    int demolished = 0;
                    try
                    {
                        List<TileZone> zones = c.zones;
                        if (zones != null)
                        {
                            for (int zi = 0; zi < zones.Count; zi++)
                            {
                                TileZone z = zones[zi];
                                if (z == null || z.tiles == null) continue;
                                WorldTile[] tiles = z.tiles;
                                for (int ti = 0; ti < tiles.Length; ti++)
                                {
                                    WorldTile t = tiles[ti];
                                    if (t == null || !t.hasBuilding()) continue;
                                    try { t.building.startDestroyBuilding(); demolished++; } catch { }
                                }
                            }
                        }
                    }
                    catch { }

            try { World.world.cities.removeObject(c); } catch { }
            ZongFaZhiExt.Cities.StrongholdSystem.RefreshSmoothCityBordersAfterRemoval();
                    _firstSeen.Remove(id);
                    CleanedEmpty++;
                    ExtLog.Info("NeutralCity: 无主空城 [" + nm + "] 清理（无王国、无人已 ≥2 秒）→ 拆建筑 " + demolished + " 并移除");
                }
            }
            catch (Exception e) { ExtLog.Debug("NeutralCity.FrameTick: " + e.Message); }
        }
    }
}
