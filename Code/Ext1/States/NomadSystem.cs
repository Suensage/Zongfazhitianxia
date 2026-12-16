using System;
using System.Collections.Generic;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 需求15 / 第三批 C2：游牧国家的城市规则。
    ///
    /// ═══ 用户定的规则 ═══
    ///
    ///   ① 游牧**不能通过武力征服**突破城池上限；
    ///      超过上限时，放弃人口最少的城市，居民并入最近的本国城市。
    ///   ② 每年检查一次：把首都迁到人口最多的城市。
    ///
    /// 原版的 `Kingdom.getMaxCities()` 只限制「建城」，武力征服不受限。
    /// 所以这里每年检查一次，超了就把最没人的那座放弃掉。
    ///
    /// ═══ 放弃一座城怎么做 ═══
    ///
    ///   1. 把居民 joinCity 到最近的本国城市（Actor.joinCity，原版迁移接口）
    ///   2. 拆掉城里的建筑（startDestroyBuilding → 走原版移除流程）
    ///   3. World.world.cities.removeObject(city) —— 原版唯一的城市移除入口
    ///      （内部会 destroyCity：清 zone 归属、清装备、清单位、从王国移除）
    /// ═══
    /// </summary>
    internal static class NomadSystem
    {
        public static bool Enabled = true;

        private static int _lastYear = int.MinValue;
        private static int _worldSeed = int.MinValue;

        // 诊断统计
        public static int Relocations, Abandoned, MovedActors, DestroyedBuildings;

        public static void Reset()
        {
            _lastYear = int.MinValue;
            _worldSeed = int.MinValue;
            Relocations = Abandoned = MovedActors = DestroyedBuildings = 0;
        }

        public static void Tick()
        {
            if (!Enabled) return;

            try
            {
                if (World.world == null || World.world.kingdoms == null) return;

                int seed = 0;
                try { seed = MapBox.current_world_seed_id; } catch { }
                if (seed != _worldSeed)
                {
                    _worldSeed = seed;
                    _lastYear = int.MinValue;
                }

                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }

                if (year == _lastYear) return;
                _lastYear = year;

                List<Kingdom> list = World.world.kingdoms.list;
                if (list == null) return;

                for (int i = 0; i < list.Count; i++)
                {
                    Kingdom k = list[i];
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt()) continue; } catch { }

                    if (!StateKindSystem.IsNomadicLike(k)) continue;

                    EnsureCapital(k);
                    TrimOverCap(k);
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("NomadSystem.Tick: " + e.Message);
            }
        }

        // ═══════════ ① 迁都到人口最多的城市 ═══════════

        private static void EnsureCapital(Kingdom pKingdom)
        {
            try
            {
                List<City> cities = pKingdom.cities;
                if (cities == null || cities.Count == 0) return;

                City best = null;
                int bestPop = -1;

                for (int i = 0; i < cities.Count; i++)
                {
                    City c = cities[i];
                    if (c == null || c.data == null) continue;
                    int pop = 0;
                    try { pop = c.getPopulationPeople(); } catch { }
                    if (pop > bestPop) { bestPop = pop; best = c; }
                }

                if (best == null) return;
                if (pKingdom.capital == best) return;

                string oldName = pKingdom.capital != null ? pKingdom.capital.name : "（无）";

                pKingdom.setCapital(best);
                Relocations++;

                ExtLog.Info($"NomadCapital: [{pKingdom.name}] 迁都 {oldName} → {best.name}（人口 {bestPop}）");
            }
            catch (Exception e)
            {
                ExtLog.Debug("NomadSystem.EnsureCapital: " + e.Message);
            }
        }

        // ═══════════ ② 超上限弃城 ═══════════

        private static void TrimOverCap(Kingdom pKingdom)
        {
            try
            {
                int cap = 1;
                try { cap = pKingdom.getMaxCities(); } catch { }
                if (cap < 1) cap = 1;

                int guard = 0;

                while (guard++ < 16)
                {
                    List<City> cities = pKingdom.cities;
                    if (cities == null) break;

                    // 据点不计入城市数（需求22）：只数非据点城
                    int realCount = 0;
                    for (int i = 0; i < cities.Count; i++)
                    {
                        City c0 = cities[i];
                        if (c0 == null || c0.data == null) continue;
                        try { if (c0.isRekt() || !c0.isAlive() || c0.kingdom != pKingdom) continue; } catch { continue; }
                        if (StateKindSystem.GetCityKind(c0) == StateKind.Stronghold) continue;
                        realCount++;
                    }
                    if (realCount <= 1) break;
                    if (realCount <= cap) break;

                    // 选人口最少、且不是首都的城市（据点不参与弃城）
                    City victim = null;
                    int victimPop = int.MaxValue;

                    for (int i = 0; i < cities.Count; i++)
                    {
                        City c = cities[i];
                        if (c == null || c.data == null) continue;
                        if (c == pKingdom.capital) continue;
                        try { if (c.isRekt() || !c.isAlive() || c.kingdom != pKingdom) continue; } catch { continue; }
                        if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue;

                        int pop = 0;
                        try { pop = c.getPopulationPeople(); } catch { }

                        if (pop < victimPop) { victimPop = pop; victim = c; }
                    }

                    if (victim == null) break;

                    City target = NearestOther(pKingdom, victim);
                    if (target == null) break;

                    Abandon(pKingdom, victim, target, cap);
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("NomadSystem.TrimOverCap: " + e.Message);
            }
        }

        private static void Abandon(Kingdom pKingdom, City pVictim, City pTarget, int pCap)
        {
            try
            {
                // 1) 迁移居民到最近的本国城市
                int moved = 0;
                try
                {
                    var units = new List<Actor>();
                    foreach (Actor a in pVictim.getUnits())
                    {
                        if (a != null) units.Add(a);
                    }

                    for (int i = 0; i < units.Count; i++)
                    {
                        Actor a = units[i];
                        try
                        {
                            if (a == null || a.asset == null) continue;
                            if (a.asset.is_boat) continue;
                            if (!a.isAlive()) continue;

                            a.joinCity(pTarget);
                            moved++;
                        }
                        catch { }
                    }
                }
                catch { }

                // 2) 拆建筑（走原版 startDestroyBuilding，让建筑自然进入移除流程）
                int demolished = 0;
                try
                {
                    List<TileZone> zones = pVictim.zones;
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
                                try
                                {
                                    t.building.startDestroyBuilding();
                                    demolished++;
                                }
                                catch { }
                            }
                        }
                    }
                }
                catch { }

                string vName = pVictim.name;

                // 需求16：把该城的牲畜一并迁到目标城市（游牧弃城时牲畜随居民迁徙）
                try { LivestockSystem.MigrateFromCity(pVictim, pTarget); } catch { }

                // 3) 移除城市（原版唯一入口）
                World.world.cities.removeObject(pVictim);

                Abandoned++;
                MovedActors += moved;
                DestroyedBuildings += demolished;

                ExtLog.Info($"NomadAbandon: [{pKingdom.name}] 城 {pKingdom.countCities()} / 上限 {pCap}" +
                            $" → 放弃 [{vName}]（人口 {moved} 迁入 [{pTarget.name}]，拆建筑 {demolished}）");

                // 史官：游牧弃城
                try { ZongFaZhiExt.Chronicle.Ext1Chronicle.NomadAbandon(pKingdom, vName, pTarget.name, moved); } catch { }
            }
            catch (Exception e)
            {
                ExtLog.Debug("NomadSystem.Abandon: " + e.Message);
            }
        }

        /// <summary>离 pFrom 最近的本国城市（按 city_center 的平方距离）。</summary>
        private static City NearestOther(Kingdom pKingdom, City pFrom)
        {
            try
            {
                List<City> cities = pKingdom.cities;
                if (cities == null) return null;

                Vector2 p = pFrom.city_center;
                City best = null;
                float bestD = float.MaxValue;

                for (int i = 0; i < cities.Count; i++)
                {
                    City c = cities[i];
                    if (c == null || c == pFrom || c.data == null) continue;

                    Vector2 q = c.city_center;
                    float dx = q.x - p.x;
                    float dy = q.y - p.y;
                    float d = dx * dx + dy * dy;
                    if (d < bestD) { bestD = d; best = c; }
                }

                return best;
            }
            catch { return null; }
        }

        public static string Stat()
        {
            return $"迁都 {Relocations} 次，弃城 {Abandoned} 座，迁移居民 {MovedActors}，拆建筑 {DestroyedBuildings}";
        }
    }
}
