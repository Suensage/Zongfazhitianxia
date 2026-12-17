using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Armies
{
    /// <summary>
    /// 需求7：军队跟随行军 —— 解决大地图远距开战的寻路卡顿。
    ///
    /// ═══ 问题 ═══
    ///
    /// 大地图上两支军队相隔 1000+ 格交战时：
    ///   · 每个单位都跑自己的 A* 寻路
    ///   · MapBox.calcPath 的 max_open_list = -1（无上限）
    ///   · 20 个单位 × 数万节点搜索 = 严重卡顿
    ///
    /// ═══ 方案 ═══
    ///
    /// 行军时队员不跑自己的 AI，改为跟随队长：
    ///   · 队长正常寻路（1 次 A*）
    ///   · 队员只做「朝队长方向走一格」（8 邻域，无 A*）
    ///
    /// 三个状态：
    ///   Gathering  集结中：等所有人在队长 10 格内，60 秒超时强制出发
    ///   Marching   行军中：队员跟随，3 秒不动则解禁该单位的 AI
    ///   Combat     战斗中：检测到接敌，全员恢复正常 AI
    ///
    /// ═══ 用户确认的选择 ═══
    ///   · 跟随用「局部 8 邻域移动」（方案 A）
    ///   · 集结到达判定沿用原版 10 格
    ///   · 集结上限 60 秒
    ///   · 卡住解禁阈值 3 秒
    /// ═══
    /// </summary>
    internal static class ArmyFollowSystem
    {
        // ═══════════ 参数 ═══════════

        /// <summary>集结到达半径（格）—— 沿用原版 BehWarriorCaptainWait 的 10 格。</summary>
        public const float GATHER_RADIUS = 10f;

        /// <summary>集结超时（秒）。超时后强制出发。</summary>
        public const float GATHER_TIMEOUT = 60f;

        /// <summary>卡住判定阈值（秒）。队员这么久没换格子就解禁它的 AI。</summary>
        public const float STUCK_TIMEOUT = 3f;

        /// <summary>跟随时的「已到位」半径（平方）。2 格以内不动。</summary>
        public const float NEAR_LEADER_SQR = 4f;

        // ═══════════ 状态 ═══════════

        private enum Phase { Gathering, Marching }

        private sealed class ArmyTrack
        {
            public Phase phase = Phase.Gathering;
            public float gatherStart = -1f;
            public int lastCount;
        }

        /// <summary>军队状态：armyId → 跟踪数据。</summary>
        private static readonly Dictionary<long, ArmyTrack> _armies = new Dictionary<long, ArmyTrack>();

        /// <summary>单位卡住计时：actorId → 已停滞秒数。</summary>
        private static readonly Dictionary<long, float> _stuck = new Dictionary<long, float>();

        /// <summary>单位上一帧所在格：actorId → tile。</summary>
        private static readonly Dictionary<long, WorldTile> _lastTile = new Dictionary<long, WorldTile>();

        /// <summary>已被解禁的单位（本次行军中不再跟随）。</summary>
        private static readonly HashSet<long> _released = new HashSet<long>();

        // 诊断
        public static int FollowTicks, ReleasedStuck, ReleasedCombat;
        public static bool Enabled = true;

        private static bool _patched;

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            try
            {
                // 拦截 AiSystem<Actor,...>.update()
                Type tAi = typeof(Actor).GetField("ai",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.FieldType;

                if (tAi == null) { ExtLog.Warn("ArmyFollow: 找不到 Actor.ai 字段"); return; }

                MethodInfo m = tAi.GetMethod("update",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m == null) { ExtLog.Warn("ArmyFollow: 找不到 AiSystem.update"); return; }

                pHarmony.Patch(m,
                    prefix: new HarmonyMethod(typeof(ArmyFollowSystem), nameof(UpdatePrefix)));

                _patched = true;
                ExtLog.Info($"ArmyFollow: 已挂 {tAi.Name}.update（队员跟随队长）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("ArmyFollow: 挂载失败 " + e.Message);
            }
        }

        // ═══════════ 拦截 ═══════════

        /// <summary>
        /// AiSystem.update() 的 Prefix。
        ///
        /// 返回 false = 跳过原 AI，由我们接管。
        /// </summary>
        private static bool UpdatePrefix(object __instance)
        {
            if (!Enabled) return true;

            try
            {
                Actor actor = GetOwner(__instance);
                if (actor == null || actor.data == null) return true;

                // 2026-12-22 中央军出征/班师：队长带路（返回 true=本 tick 已接管）→ 跳过原 AI；
                //   队员仍走下面的「跟随队长」（ArmyFollow 现有逻辑，不依赖 attack order）。
                try { if (CentralArmySystem.IsCentralLeader(actor) && CentralArmySystem.DriveLeader(actor)) return false; } catch { }

                // 只处理「队员」（有军队且不是队长）
                if (!SafeIsWarrior(actor)) return true;

                Army army = actor.army;
                if (army == null || army.data == null) return true;

                // 战斗中 → 用原 AI
                if (IsInCombat(actor))
                {
                    // 中央军：战斗时放回原 AI，但**不永久解禁**（打完还要继续跟队长出征/回京）→ 不加入 _released。
                    // 旁路军/主军照旧 ReleaseForCombat。
                    bool central = false;
                    try { central = CentralArmySystem.IsCentral(army); } catch { }
                    if (!central) ReleaseForCombat(actor);
                    return true;
                }

                // 该单位已被解禁（卡住过）→ 用原 AI
                if (_released.Contains(actor.getID())) return true;

                long armyId = army.getID();
                ArmyTrack track = GetTrack(armyId);

                // 更新卡住计时
                UpdateStuck(actor);

                // 卡住超时 → 解禁
                float stuck;
                if (_stuck.TryGetValue(actor.getID(), out stuck) && stuck > STUCK_TIMEOUT)
                {
                    _released.Add(actor.getID());
                    ReleasedStuck++;

                    if (ReleasedStuck <= 5)
                        ExtLog.Info($"ArmyFollow: {actor.getName()} 卡住 {stuck:F1}s → 解禁 AI");
                    return true;
                }

                Actor leader = SafeCaptain(army);
                if (leader == null) return true;

                // ── 集结阶段 ──
                if (track.phase == Phase.Gathering)
                {
                    float elapsed = Time.realtimeSinceStartup - track.gatherStart;

                    if (elapsed > GATHER_TIMEOUT || AllNearLeader(army, leader))
                    {
                        track.phase = Phase.Marching;
                        if (ExtLog.Verbose)
                            ExtLog.Debug($"ArmyFollow: 军队 {army.name} 集结完成（{elapsed:F1}s）→ 行军");
                    }
                }

                // ── 跟随 ──
                FollowLeader(actor, leader);
                FollowTicks++;
                return false;
            }
            catch (Exception e)
            {
                ExtLog.Debug("ArmyFollow.UpdatePrefix: " + e.Message);
                return true;
            }
        }

        // ═══════════ 跟随逻辑 ═══════════

        /// <summary>让队员朝队长方向走一格（8 邻域，不做 A*）。</summary>
        private static void FollowLeader(Actor actor, Actor leader)
        {
            WorldTile myTile = actor.current_tile;
            WorldTile leaderTile = leader.current_tile;
            if (myTile == null || leaderTile == null) return;

            // 已经在队长身边 → 停下
            float dx = myTile.posV3.x - leaderTile.posV3.x;
            float dy = myTile.posV3.y - leaderTile.posV3.y;
            if (dx * dx + dy * dy <= NEAR_LEADER_SQR)
            {
                try { actor.stopMovement(); } catch { }
                return;
            }

            // 找朝队长的下一格
            WorldTile next = StepToward(myTile, leaderTile);
            if (next == null) return;

            try { actor.moveTo(next); } catch { }
        }

        /// <summary>
        /// 在 8 邻域里挑一个「朝目标方向」且可走的格子。
        ///
        /// 只做局部判断，不做全局寻路。
        /// </summary>
        private static WorldTile StepToward(WorldTile pFrom, WorldTile pTo)
        {
            try
            {
                int dx = Math.Sign(pTo.x - pFrom.x);
                int dy = Math.Sign(pTo.y - pFrom.y);

                // 优先走对角线（更接近直线），其次走轴方向
                int[] orderX = { dx, dx, 0, dx, 0, -dx, -dx, 0 };
                int[] orderY = { dy, 0, dy, -dy, dy, dy, 0, -dy };

                WorldTile[,] map = World.world.tiles_map;
                if (map == null) return null;

                int w = map.GetLength(0);
                int h = map.GetLength(1);

                for (int i = 0; i < orderX.Length; i++)
                {
                    int nx = pFrom.x + orderX[i];
                    int ny = pFrom.y + orderY[i];
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;

                    WorldTile t = map[nx, ny];
                    if (t == null) continue;
                    if (t.is_liquid) continue;          // 不能走水（简易判断）
                    if (IsHighMountain(t)) continue;    // 高山不可走

                    return t;
                }
            }
            catch { }

            return null;
        }

        private static bool IsHighMountain(WorldTile pTile)
        {
            try { return pTile.main_type.rank_type == TileRank.High; } catch { return false; }
        }

        // ═══════════ 集结判定 ═══════════

        /// <summary>所有队员是否都在队长 10 格内。</summary>
        private static bool AllNearLeader(Army army, Actor leader)
        {
            try
            {
                List<Actor> units = army.units;
                if (units == null || units.Count == 0) return true;

                WorldTile lt = leader.current_tile;
                if (lt == null) return false;

                // 采样检查（单位多时只查一半，省性能）
                int step = units.Count > 40 ? 2 : 1;

                for (int i = 0; i < units.Count; i += step)
                {
                    Actor u = units[i];
                    if (u == null || u.data == null || !u.isAlive()) continue;

                    WorldTile ut = u.current_tile;
                    if (ut == null) continue;

                    float dx = ut.posV3.x - lt.posV3.x;
                    float dy = ut.posV3.y - lt.posV3.y;
                    if (dx * dx + dy * dy > GATHER_RADIUS * GATHER_RADIUS) return false;
                }

                return true;
            }
            catch { return false; }
        }

        // ═══════════ 卡住检测 ═══════════

        private static void UpdateStuck(Actor actor)
        {
            try
            {
                long id = actor.getID();
                WorldTile cur = actor.current_tile;

                WorldTile last;
                if (_lastTile.TryGetValue(id, out last) && ReferenceEquals(last, cur))
                {
                    float t;
                    _stuck.TryGetValue(id, out t);
                    _stuck[id] = t + Time.deltaTime;
                }
                else
                {
                    _lastTile[id] = cur;
                    _stuck[id] = 0f;
                }
            }
            catch { }
        }

        // ═══════════ 战斗判定 ═══════════

        /// <summary>
        /// 是否处于战斗中。
        ///
        /// 不用 checkEnemyTargets（它有副作用，会切换任务），
        /// 只读现有状态。
        /// </summary>
        private static bool IsInCombat(Actor actor)
        {
            try
            {
                // 已有攻击目标
                if (actor.has_attack_target) return true;

                // 军队处于战斗任务
                if (actor.hasTask())
                {
                    var task = actor.ai.task;
                    if (task != null && task.in_combat) return true;
                }
            }
            catch { }

            return false;
        }

        private static void ReleaseForCombat(Actor actor)
        {
            _released.Add(actor.getID());
            ReleasedCombat++;
        }

        // ═══════════ 工具 ═══════════

        private static ArmyTrack GetTrack(long pArmyId)
        {
            ArmyTrack t;
            if (!_armies.TryGetValue(pArmyId, out t))
            {
                t = new ArmyTrack
                {
                    phase = Phase.Gathering,
                    gatherStart = Time.realtimeSinceStartup
                };
                _armies[pArmyId] = t;
            }
            return t;
        }

        private static Actor GetOwner(object pAiSystem)
        {
            try
            {
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                // AiSystem<T...> 有 owner / _owner 字段
                Type t = pAiSystem.GetType();
                Type tt = t;
                while (tt != null && tt != typeof(object))
                {
                    foreach (string n in new[] { "owner", "_owner", "meta_object" })
                    {
                        FieldInfo f = tt.GetField(n, F);
                        if (f == null) continue;
                        var v = f.GetValue(pAiSystem);
                        if (v is Actor a) return a;
                    }
                    tt = tt.BaseType;
                }
            }
            catch { }
            return null;
        }

        private static bool SafeIsWarrior(Actor pActor)
        {
            try { return pActor.isArmyGroupWarrior(); } catch { return false; }
        }

        private static Actor SafeCaptain(Army pArmy)
        {
            try
            {
                Actor c = pArmy.getCaptain();
                if (c == null || c.data == null || !c.isAlive()) return null;
                return c;
            }
            catch { return null; }
        }

        // ═══════════ 生命周期 ═══════════

        /// <summary>每年清理一次失效记录（军队解散、单位死亡）。</summary>
        public static void AnnualCleanup()
        {
            try
            {
                var deadArmies = new List<long>();
                foreach (var kv in _armies)
                {
                    Army a = null;
                    try { a = World.world.armies.get(kv.Key); } catch { }
                    if (a == null || a.data == null || a.isRekt()) deadArmies.Add(kv.Key);
                }
                foreach (long id in deadArmies) _armies.Remove(id);

                // 清空单位级记录（量小，直接清）
                if (_stuck.Count > 5000)
                {
                    _stuck.Clear();
                    _lastTile.Clear();
                    _released.Clear();
                }
            }
            catch { }
        }

        public static void Reset()
        {
            _armies.Clear();
            _stuck.Clear();
            _lastTile.Clear();
            _released.Clear();
            FollowTicks = ReleasedStuck = ReleasedCombat = 0;
        }

        /// <summary>统计信息（调试用）。</summary>
        public static string Stat()
        {
            return $"跟随 {FollowTicks} 次，卡住解禁 {ReleasedStuck}，战斗解禁 {ReleasedCombat}，" +
                   $"跟踪军队 {_armies.Count} 支";
        }
    }
}
