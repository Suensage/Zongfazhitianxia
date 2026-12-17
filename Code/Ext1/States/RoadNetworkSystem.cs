using System;
using System.Collections.Generic;
using UnityEngine;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.Chronicle;
using ZongFaZhiExt.Patches;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 官道网络（2026-12-17）：同国城市之间通路形成道路网。
    ///
    /// ═══ 为什么可行（原版链路，IL 核实）═══
    ///   · 只要把路格塞进 city.road_tiles_to_build（City.addRoads），
    ///     城市就会自动分修路工（road_builder）：countRoads → addToJob → BehFindTile(5)
    ///     → getRoadTileToBuild → BehGoToTileTarget → BehCityActorCreateRoad → createRoadTile。
    ///   · 该链路**不查 culture**（无 roads 特质的文化也会出修路工），也不限辖区。
    ///
    /// ═══ 规则 ═══
    ///   · 范围：同国、同岛的城市。每年每城最多 1 条；每对城只排一次（pending 去重）。
    ///   · 选线：2026-12-20 用户定 **「官道修到城市篝火处」** —— 起终点 = 两城的 `city.getTile()`
    ///     （= 城心篝火 `type_bonfire` 的格子；此前是「辖区边缘 / 截断在第一个进辖区的格」→ 只到辖区边缘）。
    ///     用原版 A*（roads=true：road 格成本 ×0.01，自然贴已有路网；ocean=false 只走陆路）。
    ///   · 终点：整条路径到 B 的篝火格为止（不再在辖区边缘截断）。
    ///   · 分半施工：A 侧从 A 的篝火向中间修、B 侧从 B 的篝火向中间修，
    ///     配合修路工 2 名/城（RoadBuilderPatch）→ 两端同时开工、中途会合。
    ///   · 度上限：发起端所在路网已有 ≥MaxConnectedOthers 座同国城则不再发起；
    ///     接收端已有 >MaxConnectedOthers 座则不再接收（度约 2–3）。
    ///   · 衰减：RoadDecayPatch 接管 updateRoadDecay —— 城内路与「连到城的路网」不烂；
    ///     孤立/断网的路照旧随机衰减（城灭后路自然烂掉）。
    ///   · 历史：贯通时经 Ext1Chronicle.RoadBuilt 记本纪 + 世界全史（RoadBuilt）。
    ///
    /// ═══ 存档 ═══
    ///   不写任何存档字段；保护集/路网分量每年（或每次衰减前，按年缓存）从世界状态重算；
    ///   pending 仅用于「贯通记录去重」，读档后丢失只影响极少数跨越读档的贯通记录。
    /// </summary>
    internal static class RoadNetworkSystem
    {
        // ═══════════ 开关 / 参数 ═══════════

        public static bool Enabled = true;
        public static bool ProtectDecay = true;

        /// <summary>每城修路工上限（原版 1；RoadBuilderPatch 放宽）。</summary>
        public static int RoadBuildersPerCity = 2;

        /// <summary>官道路径最大格数（含首尾格）。
        /// 2026-12-20：起终点改到两城篝火（城心）→ 路径含两城内部段，比原来「边缘→边缘」长；
        ///   140 → 260（原 140 时 149–210 格的城对全报「超长」被封锁）。</summary>
        public const int MaxLen = 260;
        /// <summary>两城中心曼哈顿距离上限（A* 前的预筛，控开销）。</summary>
        public const int MaxCenterDistance = 190;
        /// <summary>每城每年最多尝试的候选目标城数（最近优先；首选失败时退而求其次）。</summary>
        public const int MaxCandidatesPerCity = 3;
        /// <summary>每年最多 A* 尝试次数（控年度卡顿上限）。</summary>
        public const int MaxAttemptsPerYear = 8;
        /// <summary>每年最多新开工的官道条数（控 A* 开销）。</summary>
        public const int MaxPlansPerYear = 6;
        /// <summary>一城所在路网里的同国其他城上限（发起端 ≥ 此值停发；接收端 > 此值拒收）。</summary>
        public const int MaxConnectedOthers = 2;
        /// <summary>选线失败（超长/无路/跨水…）的城对封锁年数：期间不再重复尝试（避免每年白试 + 刷日志）。</summary>
        public const int BlockPairYears = 15;
        /// <summary>pending（已规划未贯通）最长保留年数；超时清队列重排（防卡死）。</summary>
        public const int MaxPendingYears = 25;
        /// <summary>双方队列都空了却仍未贯通（工地中断）→ 滞留学年数，超时清 pending 重排。</summary>
        public const int StallYears = 3;

        // ═══════════ 状态 ═══════════

        private static bool _installed;
        private static int _lastYear = int.MinValue;
        private static int _worldSeed = int.MinValue;
        private static int _graphYear = int.MinValue;
        private static bool _graphBuilt;

        /// <summary>受保护的路格（坐标 key）：与「某一城辖区内路格」路链连通的全部路格。</summary>
        private static readonly HashSet<long> _protected = new HashSet<long>();
        /// <summary>cityId → 该城辖区内路格所属的「路网分量」集合。两城共享分量 = 已连通。</summary>
        private static readonly Dictionary<long, HashSet<int>> _cityComps = new Dictionary<long, HashSet<int>>();
        /// <summary>已规划未贯通的城对（key = 小id:大id）→ 贯通记录用。</summary>
        private static readonly Dictionary<string, PendingInfo> _pending = new Dictionary<string, PendingInfo>();
        /// <summary>选线失败的城对 → 封锁到的年份（避免年年重试超长/无路）。</summary>
        private static readonly Dictionary<string, int> _blocked = new Dictionary<string, int>();

        // 诊断
        public static int PlannedTotal;
        public static int ConnectedTotal;

        private sealed class PendingInfo
        {
            public long IdA;
            public long IdB;
            public string NameA;
            public string NameB;
            public int Year;
            /// <summary>整条官道路径的格 key（含已是路的格）——在修期间一并保护，防中段被衰减拆出缺口。</summary>
            public List<long> Tiles;
        }

        // ═══════════ 生命周期 ═══════════

        public static void Install(HarmonyLib.Harmony pHarmony)
        {
            if (_installed) return;
            _installed = true;
            RoadDecayPatch.Install(pHarmony);
            RoadBuilderPatch.Install(pHarmony);
            ExtLog.Info("RoadNetwork: 官道网络就绪（同国城际官道；每城 " + RoadBuildersPerCity
                + " 名修路工；城内路与连通官道不烂；史官记通官道）");
        }

        public static void Reset()
        {
            _lastYear = int.MinValue;
            _worldSeed = int.MinValue;
            _graphYear = int.MinValue;
            _graphBuilt = false;
            _protected.Clear();
            _cityComps.Clear();
            _pending.Clear();
            _blocked.Clear();
            PlannedTotal = 0;
            ConnectedTotal = 0;
        }

        private static void ResetWorldState()
        {
            _lastYear = int.MinValue;
            _graphYear = int.MinValue;
            _graphBuilt = false;
            _protected.Clear();
            _cityComps.Clear();
            _pending.Clear();
            _blocked.Clear();
        }

        /// <summary>换世界/读档检测：种子变了就清掉缓存与 pending（读档后旧 City 对象失效，pending 按 id 重新解析）。</summary>
        private static void EnsureWorld()
        {
            int seed = 0;
            try { seed = MapBox.current_world_seed_id; } catch { }
            if (seed != _worldSeed)
            {
                _worldSeed = seed;
                ResetWorldState();
            }
        }

        // ═══════════ 年度推进（GeoRegionMapPainter.TickInner 的 phase 5 调用）═══════════

        public static void AnnualTick()
        {
            if (!Enabled) return;
            try
            {
                if (World.world == null || World.world.cities == null || World.world.kingdoms == null) return;

                EnsureWorld();

                int year = CurrentYear();
                if (year == _lastYear) return;
                _lastYear = year;

                EnsureGraph(year);
                TryRecordPending(year);
                int planned = PlanRoads(year);
                if (planned > 0)
                {
                    ExtLog.Info($"RoadNetwork: {year} 年新规划官道 {planned} 条（累计规划 {PlannedTotal}，累计贯通 {ConnectedTotal}）");
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("RoadNetwork.AnnualTick: " + e.Message);
            }
        }

        // ═══════════ 规划 ═══════════

        private static int PlanRoads(int pYear)
        {
            int planned = 0;
            if (World.world == null || World.world.cities == null) return 0;
            List<City> list = World.world.cities.list;
            if (list == null || list.Count == 0) return 0;

            int offset = 0;
            try { offset = pYear % list.Count; if (offset < 0) offset += list.Count; } catch { }

            // 年度诊断统计（一条汇总日志，方便定位「为什么没连上」）
            int nCities = 0, linked = 0, skipSat = 0, noCand = 0, tried = 0;
            var failReasons = new Dictionary<string, int>();

            for (int n = 0; n < list.Count && planned < MaxPlansPerYear && tried < MaxAttemptsPerYear; n++)
            {
                City c = list[(n + offset) % list.Count];
                if (!IsAliveCity(c)) continue;
                if (c.kingdom == null || !IsAliveKingdom(c.kingdom)) continue;
                try { if (!c.kingdom.isCiv()) continue; } catch { continue; }
                if (c.zones == null || c.zones.Count == 0) continue;
                nCities++;
                if (GetCompOtherCount(c) > 0) linked++;

                // 注意：不再因 road_tiles_to_build 非空而跳过——原版城内修路队列长期非空（实测 10/11 城在排队），
                // 所以把官道格【追加到队尾】即可（City.addRoads 本身会去重），否则官道永远排不上。
                // 度上限（发起端）：已连通 + 在修 同国城合计
                if (GetDegree(c) >= MaxConnectedOthers) { skipSat++; continue; }

                List<City> targets = FindCandidates(c, c.kingdom, MaxCandidatesPerCity, pYear);
                if (targets == null || targets.Count == 0) { noCand++; continue; }

                bool ok = false;
                for (int ti = 0; ti < targets.Count && tried < MaxAttemptsPerYear; ti++)
                {
                    tried++;
                    string reason;
                    if (TryPlanRoad(c, targets[ti], pYear, out reason))
                    {
                        planned++;
                        ok = true;
                        break;
                    }
                    if (reason == null) reason = "?";
                    int fv;
                    failReasons.TryGetValue(reason, out fv);
                    failReasons[reason] = fv + 1;
                    // 超长/无路/跨水/未进辖区/起点异常 → 这对城封锁一段时间，别年年白试；入队失败不封锁
                    if (reason != "入队失败" && reason != "无城心" && reason != "无边界格")
                    {
                        _blocked[PairKey(c, targets[ti])] = pYear;
                    }
                }
                if (ok) continue;
            }

            if (nCities > 0 && (planned > 0 || tried > 0))
            {
                string fails = "";
                foreach (KeyValuePair<string, int> kv in failReasons)
                    fails += (fails.Length > 0 ? "、" : "") + kv.Key + "×" + kv.Value;
                ExtLog.Info($"RoadNetwork: {pYear} 年规划 {planned} 条（累计 {PlannedTotal}/{ConnectedTotal}）| 城 {nCities}：已连城 {linked}、饱和 {skipSat}、无未连城 {noCand}、试 {tried}、在修 {_pending.Count}" + (fails.Length > 0 ? ("；失败：" + fails) : ""));
            }
            return planned;
        }

        /// <summary>候选目标城：同国、同岛、未连通、未在修、接收端度不超、中心距不超；按距离升序取前 pMax 个。</summary>
        private static List<City> FindCandidates(City pCity, Kingdom pKingdom, int pMax, int pYear)
        {
            List<City> result = new List<City>();
            if (pCity == null || pKingdom == null || pKingdom.cities == null) return result;

            WorldTile ct = null;
            try { ct = pCity.getTile(); } catch { }
            if (ct == null) return result;

            List<KeyValuePair<int, City>> cands = new List<KeyValuePair<int, City>>();
            List<City> list = pKingdom.cities;
            for (int i = 0; i < list.Count; i++)
            {
                City d = list[i];
                if (d == null || d == pCity) continue;
                if (!IsAliveCity(d)) continue;
                if (d.kingdom != pKingdom) continue;
                if (d.zones == null || d.zones.Count == 0) continue;
                // 注意：对方队列非空也允许（官道格追加到队尾；City.addRoads 去重）
                // 这对城已在修 → 不再重复排
                string pk = PairKey(pCity, d);
                if (_pending.ContainsKey(pk)) continue;
                // 这对城上次选线失败（超长/无路/跨水…）→ 封锁期内不再试
                int blockedYear;
                if (_blocked.TryGetValue(pk, out blockedYear) && pYear - blockedYear < BlockPairYears) continue;
                if (Connected(pCity, d)) continue;
                // 接收端度上限（已连通 + 在修）
                if (GetDegree(d) > MaxConnectedOthers) continue;

                WorldTile dt = null;
                try { dt = d.getTile(); } catch { }
                if (dt == null) continue;

                bool same = false;
                try { same = ct.isSameIsland(dt); } catch { }
                if (!same) continue;

                int dist = Math.Abs(ct.x - dt.x) + Math.Abs(ct.y - dt.y);
                if (dist > MaxCenterDistance) continue;
                cands.Add(new KeyValuePair<int, City>(dist, d));
            }
            cands.Sort(delegate (KeyValuePair<int, City> a, KeyValuePair<int, City> b) { return a.Key.CompareTo(b.Key); });
            for (int i = 0; i < cands.Count && i < pMax; i++) result.Add(cands[i].Value);
            return result;
        }

        private static bool TryPlanRoad(City pFrom, City pTo, int pYear, out string pReason)
        {
            pReason = null;
            WorldTile fromCenter = null, toCenter = null;
            try { fromCenter = pFrom.getTile(); toCenter = pTo.getTile(); } catch { }
            if (fromCenter == null || toCenter == null) { pReason = "无城心"; return false; }

            // 起终点 = 两城的**篝火格**（city.getTile() 就是 type_bonfire 的 current_tile；2026-12-20 用户定）。
            //   此前是 PickBoundaryTile（辖区边缘）+ 路径截断在「第一个进 B 辖区的格」→ 官道只修到辖区边缘。
            WorldTile fromTile = fromCenter;
            WorldTile toTile = toCenter;
            if (fromTile == null || toTile == null || fromTile == toTile) { pReason = "无城心篝火"; return false; }

            bool same = false;
            try { same = fromTile.isSameIsland(toTile); } catch { }
            if (!same) { pReason = "跨岛"; return false; }

            List<WorldTile> path = FindPath(fromTile, toTile);
            if (path == null || path.Count < 2) { pReason = "A*无路"; return false; }

            // 2026-12-20：不再截断在辖区边缘 —— 整条路径走到 B 的篝火格为止。
            int endIdx = path.Count - 1;
            if (endIdx + 1 > MaxLen) { pReason = "超长(" + (endIdx + 1) + ")"; return false; }

            // 起点须在源城辖区（A* 若绕到别处起，跳过，次年再试）；终点须到目标城（篝火）格。
            if (!InCityZone(path[0], pFrom)) { pReason = "起点异常"; return false; }
            if (!InCityZone(path[endIdx], pTo)) { pReason = "终点未到城心"; return false; }

            // 校验：路不能铺在水上；建筑格照原版允许（原版 makeRoadsBuildings 的目标格就是建筑格，
            // createRoadTile 在建筑格上铺 top tile 是原版既有行为）——不再因路径含建筑而整条放弃。
            for (int i = 0; i <= endIdx; i++)
            {
                WorldTile t = path[i];
                if (t == null || t.is_liquid) { pReason = "跨水"; return false; }
            }

            // 拆两半：A 侧从 A 边缘向中间；B 侧从 B 边缘向中间（各自队列顺序 = 各自从近到远）
            int mid = (endIdx + 1) / 2;
            List<WorldTile> aList = new List<WorldTile>();
            List<WorldTile> bList = new List<WorldTile>();
            for (int i = 0; i < mid; i++) { WorldTile t = path[i]; if (!IsRoad(t)) aList.Add(t); }
            for (int i = endIdx; i >= mid; i--) { WorldTile t = path[i]; if (!IsRoad(t)) bList.Add(t); }
            if (aList.Count == 0 && bList.Count == 0) return false;

            try { if (aList.Count > 0) pFrom.addRoads(aList); }
            catch (Exception e) { ExtLog.Debug("RoadNetwork.AddRoads(from): " + e.Message); pReason = "入队失败"; return false; }
            try { if (bList.Count > 0) pTo.addRoads(bList); }
            catch (Exception e) { ExtLog.Debug("RoadNetwork.AddRoads(to): " + e.Message); }

            List<long> pathKeys = new List<long>(endIdx + 1);
            for (int i = 0; i <= endIdx; i++) pathKeys.Add(Key(path[i]));
            AddPending(pFrom, pTo, pYear, pathKeys);
            PlannedTotal++;
            ExtLog.Info($"RoadNetwork: 规划官道 {pFrom.name}↔{pTo.name}：路径 {endIdx + 1} 格（{pFrom.name} 侧 {aList.Count} / {pTo.name} 侧 {bList.Count}；起终点=城心篝火）");
            return true;
        }

        // ═══════════ A* 选线（复用原版 pathfinding_param：roads=true / ocean=false）═══════════

        private static List<WorldTile> FindPath(WorldTile pFrom, WorldTile pTo)
        {
            if (pFrom == null || pTo == null || pFrom == pTo) return null;
            try
            {
                MapBox w = World.world;
                if (w == null || w.pathfinding_param == null) return null;
                w.pathfinding_param.resetParam();
                w.pathfinding_param.roads = true;   // road 格成本 ×0.01 → 自然贴已有路网
                w.pathfinding_param.ocean = false;
                w.pathfinding_param.ground = true;  // 只走 ground 陆地（A* 原生不避开湖泊/河流 → 靠 ground 过滤）
                List<WorldTile> path = new List<WorldTile>();
                bool ok = w.calcPath(pFrom, pTo, path);
                try { w.pathfinding_param.resetParam(); } catch { }
                if (!ok || path == null || path.Count == 0) return null;
                return path;
            }
            catch (Exception e)
            {
                ExtLog.Debug("RoadNetwork.FindPath: " + e.Message);
                return null;
            }
        }

        // ═══════════ 贯通记录（史官）═══════════

        private static void TryRecordPending(int pYear)
        {
            if (_pending.Count == 0) return;

            // ★ 强制重算路网图：EnsureGraph 原本按年缓存；当年新铺通的路在缓存里看不到 →
            //   会把「其实已连通」误判成「施工中断」（实际道路已通、只是没记贯通）。
            //   这里只在有 pending 时重算（衰减 tick ~1-2 秒一次，开销可接受）。
            _graphBuilt = false;
            EnsureGraph(pYear);

            List<string> keys = new List<string>(_pending.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                string k = keys[i];
                PendingInfo p;
                if (!_pending.TryGetValue(k, out p) || p == null) { DropPending(k); continue; }
                City a = FindCity(p.IdA);
                City b = FindCity(p.IdB);
                if (!IsAliveCity(a) || !IsAliveCity(b))
                {
                    DropPending(k);
                    ExtLog.Info($"RoadNetwork: 官道 {p.NameA}↔{p.NameB} 取消（城已亡/失载）");
                    continue;
                }

                if (!Connected(a, b))
                {
                    int age = pYear - p.Year;
                    bool qaEmpty = a.road_tiles_to_build == null || a.road_tiles_to_build.Count == 0;
                    bool qbEmpty = b.road_tiles_to_build == null || b.road_tiles_to_build.Count == 0;
                    if (qaEmpty && qbEmpty && age > StallYears)
                    {
                        // 工地中断（队列已空但路没连上）：清 pending，来年重排
                        DropPending(k);
                        ExtLog.Info($"RoadNetwork: 官道 {a.name}↔{b.name} 施工中断（{age} 年未贯通），来年重排");
                    }
                    else if (age > MaxPendingYears)
                    {
                        // 长期未成：只清掉【本对官道】的路径格（别清整条城队列 —— 否则会连带清掉
                        // 该城其它在修官道/原版城内修路排队的格子 → 误伤成「施工中断」）。
                        RemoveOwnTiles(a, p.Tiles);
                        RemoveOwnTiles(b, p.Tiles);
                        DropPending(k);
                        ExtLog.Warn($"RoadNetwork: 官道 {a.name}↔{b.name} 超时（{age} 年），清本路队列格重排");
                    }
                    continue;
                }

                DropPending(k);
                ConnectedTotal++;
                try
                {
                    if (a.kingdom != null && IsAliveKingdom(a.kingdom))
                        Ext1Chronicle.RoadBuilt(a.kingdom, a, b);
                }
                catch { }
                try
                {
                    if (b.kingdom != null && IsAliveKingdom(b.kingdom) && b.kingdom != a.kingdom)
                        Ext1Chronicle.RoadBuilt(b.kingdom, b, a);
                }
                catch { }
                ExtLog.Info($"RoadNetwork: 官道贯通 {a.name}↔{b.name}（{pYear} 年，累计 {ConnectedTotal} 条）");
            }
        }

        /// <summary>把指定路径格从该城待修队列里摘掉（超时重排用；不动其它格子）。</summary>
        private static void RemoveOwnTiles(City pCity, List<long> pTiles)
        {
            if (pCity == null || pTiles == null || pTiles.Count == 0) return;
            try
            {
                List<WorldTile> q = pCity.road_tiles_to_build;
                if (q == null || q.Count == 0) return;
                HashSet<long> set = new HashSet<long>(pTiles);
                for (int i = q.Count - 1; i >= 0; i--)
                {
                    WorldTile t = q[i];
                    if (t == null) { q.RemoveAt(i); continue; }
                    if (set.Contains(Key(t))) q.RemoveAt(i);
                }
            }
            catch { }
        }

        private static void AddPending(City pFrom, City pTo, int pYear, List<long> pTiles)
        {
            string k = PairKey(pFrom, pTo);
            if (_pending.ContainsKey(k)) return;
            _pending[k] = new PendingInfo
            {
                IdA = KeyOfCity(pFrom),
                IdB = KeyOfCity(pTo),
                NameA = pFrom.name ?? "?",
                NameB = pTo.name ?? "?",
                Year = pYear,
                Tiles = pTiles
            };
        }

        /// <summary>移除 pending 并让路网图下次重算（新连通的官道立刻进保护集；断掉的旧路失去保护）。</summary>
        private static void DropPending(string pKey)
        {
            _pending.Remove(pKey);
            _graphBuilt = false;
        }

        private static City FindCity(long pId)
        {
            if (pId < 0L || World.world == null || World.world.cities == null || World.world.cities.list == null) return null;
            List<City> list = World.world.cities.list;
            for (int i = 0; i < list.Count; i++)
            {
                City c = list[i];
                if (c != null && KeyOfCity(c) == pId) return c;
            }
            return null;
        }

        private static string PairKey(City a, City b)
        {
            long ia = 0, ib = 0;
            try { ia = a.getID(); ib = b.getID(); } catch { }
            if (ia > ib) { long t = ia; ia = ib; ib = t; }
            return ia + ":" + ib;
        }

        // ═══════════ 路网图（保护集 + 分量）：每年算一次 / 衰减前按年缓存 ═══════════

        private static void EnsureGraph(int pYear)
        {
            EnsureWorld();
            if (_graphBuilt && _graphYear == pYear) return;
            _graphBuilt = true;
            _graphYear = pYear;
            _protected.Clear();
            _cityComps.Clear();

            if (World.world == null || World.world.cities == null || World.world.cities.list == null) return;
            List<City> cities = World.world.cities.list;

            // 1) 种子：所有城辖区内的路格
            List<WorldTile> seeds = new List<WorldTile>();
            for (int i = 0; i < cities.Count; i++)
            {
                City c = cities[i];
                if (!IsAliveCity(c) || c.zones == null) continue;
                for (int zi = 0; zi < c.zones.Count; zi++)
                {
                    TileZone z = c.zones[zi];
                    if (z == null || z.tiles == null) continue;
                    for (int ti = 0; ti < z.tiles.Length; ti++)
                    {
                        WorldTile t = z.tiles[ti];
                        if (t != null && IsRoad(t)) seeds.Add(t);
                    }
                }
            }
            if (seeds.Count == 0) return;

            // 2) 从种子沿 8 邻接路链 BFS：分量编号 + 受保护集 + 城→分量
            Dictionary<long, int> compOf = new Dictionary<long, int>();
            Stack<WorldTile> stack = new Stack<WorldTile>();
            int compId = 0;
            for (int s = 0; s < seeds.Count; s++)
            {
                WorldTile seed = seeds[s];
                long sk = Key(seed);
                if (compOf.ContainsKey(sk)) continue;

                compId++;
                compOf[sk] = compId;
                stack.Push(seed);
                while (stack.Count > 0)
                {
                    WorldTile t = stack.Pop();
                    long tk = Key(t);
                    _protected.Add(tk);

                    try
                    {
                        TileZone tz = t.zone;
                        if (tz != null && tz.city != null && tz.city.data != null && tz.city.isAlive())
                        {
                            long cid = tz.city.getID();
                            HashSet<int> set;
                            if (!_cityComps.TryGetValue(cid, out set))
                            {
                                set = new HashSet<int>();
                                _cityComps[cid] = set;
                            }
                            set.Add(compId);
                        }
                    }
                    catch { }

                    WorldTile[] ns = t.neighboursAll;
                    if (ns == null) continue;
                    for (int j = 0; j < ns.Length; j++)
                    {
                        WorldTile nb = ns[j];
                        if (nb == null || !IsRoad(nb)) continue;
                        long nk = Key(nb);
                        if (compOf.ContainsKey(nk)) continue;
                        compOf[nk] = compId;
                        stack.Push(nb);
                    }
                }
            }
        }

        /// <summary>2026-12-18：对外——两城是否已由官道贯通（运输损耗折扣用；按当前年份刷新路网图）。</summary>
        public static bool RoadConnected(City a, City b)
        {
            try
            {
                if (a == null || b == null || ReferenceEquals(a, b)) return false;
                EnsureGraph(CurrentYear());
                return Connected(a, b);
            }
            catch { return false; }
        }

        private static bool Connected(City a, City b)
        {
            if (a == null || b == null) return false;
            HashSet<int> sa, sb;
            if (!_cityComps.TryGetValue(KeyOfCity(a), out sa) || sa == null || sa.Count == 0) return false;
            if (!_cityComps.TryGetValue(KeyOfCity(b), out sb) || sb == null || sb.Count == 0) return false;
            foreach (int c in sa)
            {
                if (sb.Contains(c)) return true;
            }
            return false;
        }

        private static int GetCompOtherCount(City pCity)
        {
            if (pCity == null) return 0;
            HashSet<int> mine;
            if (!_cityComps.TryGetValue(KeyOfCity(pCity), out mine) || mine == null || mine.Count == 0) return 0;
            Kingdom k = pCity.kingdom;
            if (k == null || k.cities == null) return 0;
            int n = 0;
            List<City> list = k.cities;
            for (int i = 0; i < list.Count; i++)
            {
                City d = list[i];
                if (d == null || d == pCity || !IsAliveCity(d)) continue;
                if (Connected(pCity, d)) n++;
            }
            return n;
        }

        /// <summary>在修（已规划未贯通）的城对里涉及该城的数量。</summary>
        private static int PendingOtherCount(City pCity)
        {
            if (pCity == null || _pending.Count == 0) return 0;
            long id = KeyOfCity(pCity);
            int n = 0;
            foreach (PendingInfo p in _pending.Values)
            {
                if (p == null) continue;
                if (p.IdA == id || p.IdB == id) n++;
            }
            return n;
        }

        /// <summary>度 = 已连通同国城 + 在修同国城（发起/接收上限都用它，防止「多条在修」把度顶爆）。</summary>
        private static int GetDegree(City pCity)
        {
            return GetCompOtherCount(pCity) + PendingOtherCount(pCity);
        }

        private static long KeyOfCity(City c)
        {
            try { return c.getID(); } catch { return -1L; }
        }

        // ═══════════ 道路衰减（由 RoadDecayPatch 的 prefix 调用；原版逻辑的替换版）═══════════

        /// <summary>
        /// 原版 updateRoadDecay：随机抽一个 zone →（有城+有文化+文化带 roads）50% 豁免 → 50% 返回
        /// → 随机遍历该 zone 格子，每格 50% 跳过，遇 road 拆掉。
        ///
        /// 改版：有城的 zone 内路全部保护（不看文化）；荒野 zone 里只拆「不在 _protected（不连任何城）」
        /// 的路；孤立/断网的路照旧慢慢烂掉。概率节奏与原版一致。
        /// </summary>
        public static void DecayTick()
        {
            if (!Enabled) return;
            try
            {
                if (World.world == null || World.world.zone_calculator == null) return;
                List<TileZone> zones = World.world.zone_calculator.zones;
                if (zones == null || zones.Count == 0) return;

                int year = CurrentYear();
                EnsureGraph(year);
                TryRecordPending(year);

                TileZone zone = zones[UnityEngine.Random.Range(0, zones.Count)];
                if (zone == null || zone.tiles == null) return;

                bool hasCity = false;
                try { hasCity = zone.city != null && zone.city.data != null && zone.city.isAlive(); } catch { }
                if (hasCity) return;   // 城内路一律保护

                if (UnityEngine.Random.value < 0.5f) return;   // 荒野：50% 不动

                // 在修官道的整条路径（含尚未铺/已是路的格）也保护：
                // 否则中段在「当年路网图还没重算」前被衰减拆掉 → 两端修完却断成缺口 → 施工中断。
                HashSet<long> inProgress = null;
                if (_pending.Count > 0)
                {
                    inProgress = new HashSet<long>();
                    foreach (PendingInfo pi in _pending.Values)
                    {
                        if (pi == null || pi.Tiles == null) continue;
                        for (int k = 0; k < pi.Tiles.Count; k++) inProgress.Add(pi.Tiles[k]);
                    }
                }

                WorldTile[] tiles = zone.tiles;
                for (int i = 0; i < tiles.Length; i++)
                {
                    if (UnityEngine.Random.value < 0.5f) continue;
                    WorldTile t = tiles[i];
                    if (t == null || !IsRoad(t)) continue;
                    long tk = Key(t);
                    if (_protected.Contains(tk)) continue;   // 连通到城的路网：保护
                    if (inProgress != null && inProgress.Contains(tk)) continue;  // 在修官道：保护
                    try { MapAction.decreaseTile(t, false, "flash"); } catch { }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("RoadNetwork.DecayTick: " + e.Message);
            }
        }

        // ═══════════ 小工具 ═══════════

        private static bool IsRoad(WorldTile t)
        {
            if (t == null) return false;
            try { return t.Type != null && t.Type.road; } catch { return false; }
        }

        private static bool InCityZone(WorldTile t, City pCity)
        {
            if (t == null || pCity == null) return false;
            try { TileZone z = t.zone; return z != null && z.city == pCity; } catch { return false; }
        }

        private static long Key(WorldTile t)
        {
            return ((long)(uint)t.x << 32) | (uint)t.y;
        }

        private static int CurrentYear()
        {
            try { return Date.getCurrentYear(); } catch { return 0; }
        }

        private static bool IsAliveCity(City c)
        {
            if (c == null || c.data == null) return false;
            try { if (c.isRekt() || !c.isAlive()) return false; } catch { return false; }
            return true;
        }

        private static bool IsAliveKingdom(Kingdom k)
        {
            if (k == null || k.data == null) return false;
            try { if (k.isRekt() || !k.isAlive()) return false; } catch { return false; }
            return true;
        }
    }
}
