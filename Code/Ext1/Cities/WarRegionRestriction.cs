using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 需求8：宣战的大区限制。
    ///
    /// ═══ 规则（用户指定）═══
    ///
    ///   · 皇帝：不受限制，可以进攻任何国家
    ///   · 其他国家：只能进攻「本国大区」或「相邻大区」的国家
    ///
    /// ═══ 为什么需要 ═══
    ///
    /// 大地图上两个相距 1500 格的国家开战，单位需要长途寻路：
    ///   MapBox.calcPath 的 max_open_list = -1（无上限）
    ///   → A* 搜索数十万节点 → 严重卡顿
    ///
    /// 限制宣战范围能从根源上避免远距战争。
    ///
    /// ═══ 拦截点 ═══
    ///
    /// DiplomacyManager.startWar(pAttacker, pDefender, pAsset, pLog)
    ///
    /// 这是所有宣战的统一入口：
    ///   · DiplomacyManager.eventSpite      （事件宣战）
    ///   · DiplomacyHelpersRebellion.start  （叛乱）
    ///   · City.useInspire                  （鼓舞）
    ///   · ImperialSystem.OpenOrthodoxWar   （正统之战，我们自己加的）
    ///
    /// ═══ 大区归属怎么算 ═══
    ///
    /// 用两国**首都**所在的大区：
    ///   · 同一个大区 → 允许
    ///   · 相邻大区   → 允许
    ///   · 其他       → 阻止
    ///
    /// 大区数据来自 GeoRegion.GetShared()（全局唯一数据源）。
    /// ═══
    /// </summary>
    internal static class WarRegionRestriction
    {
        private static bool _patched;

        // 诊断
        public static int Checked, Blocked;

        /// <summary>是否启用。可在设置里关掉。</summary>
        public static bool Enabled = true;

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            try
            {
                MethodInfo m = typeof(DiplomacyManager).GetMethod("startWar",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m == null)
                {
                    ExtLog.Warn("WarRegion: 未找到 DiplomacyManager.startWar");
                    return;
                }

                pHarmony.Patch(m,
                    prefix: new HarmonyMethod(typeof(WarRegionRestriction), nameof(StartWarPrefix)));

                _patched = true;
                ExtLog.Info("WarRegion: 已挂 DiplomacyManager.startWar（非皇帝只能打本区/邻区）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("WarRegion: 挂载失败 " + e.Message);
            }
        }

        // ═══════════ 拦截 ═══════════

        /// <summary>
        /// startWar 的 Prefix。
        ///
        /// 返回 false = 阻止这次宣战。
        /// </summary>
        private static bool StartWarPrefix(Kingdom __0, Kingdom __1, object __2)
        {
            if (!Enabled) return true;

            try
            {
                // ★ Harmony 的 __N 是「方法参数下标（从 0 起，不含 this）」：
                //   startWar(Kingdom pAttacker, Kingdom pDefender, WarTypeAsset pAsset, bool pLog)
                //   → __0=pAttacker, __1=pDefender, __2=pAsset, __3=pLog
                // （2026-12-15 修：原来写成 __1/__2/__3 错位 → __2 拿到 WarTypeAsset 被当 Kingdom，
                //   一宣战就 InvalidCastException → 游戏崩溃）
                Kingdom attacker = __0;
                Kingdom defender = __1;

                if (attacker == null || defender == null) return true;
                if (attacker.data == null || defender.data == null) return true;
                if (ReferenceEquals(attacker, defender)) return true;

                // ── 皇帝不受限制 ──
                if (IsEmperor(attacker)) return true;

                Checked++;

                // ── 取两国首都所在大区 ──
                GeoRegion.Area aArea = AreaOfKingdom(attacker);
                GeoRegion.Area dArea = AreaOfKingdom(defender);

                // 判定不了就放行（数据未就绪时不误伤）
                if (aArea == null || dArea == null) return true;

                // 同一个大区 → 允许
                if (aArea.id == dArea.id) return true;

                // 相邻大区 → 允许
                if (AreasAdjacent(aArea, dArea)) return true;

                // 其他 → 阻止
                Blocked++;

                if (Blocked <= 10 || Blocked % 50 == 0)
                {
                    ExtLog.Info($"WarRegion: 阻止 [{aArea.name}] 的 {attacker.name} " +
                                $"进攻 [{dArea.name}] 的 {defender.name}（非相邻）");
                }

                return false;
            }
            catch (Exception e)
            {
                ExtLog.Debug("WarRegion.StartWarPrefix: " + e.Message);
                return true;   // 出错就放行，不误伤
            }
        }

        // ═══════════ 皇帝判定 ═══════════

        /// <summary>该国是否是皇帝（regime == 1）。</summary>
        private static bool IsEmperor(Kingdom pKingdom)
        {
            try
            {
                if (pKingdom == null || pKingdom.data == null) return false;

                long id = pKingdom.getID();
                object record = ImperialBridge.GetRecord(id);
                if (record == null) return false;

                return ImperialBridge.GetRegime(record) == 1;
            }
            catch { return false; }
        }

        // ═══════════ 大区归属 ═══════════

        /// <summary>取王国首都所在的大区。</summary>
        private static GeoRegion.Area AreaOfKingdom(Kingdom pKingdom)
        {
            try
            {
                if (pKingdom == null) return null;

                City capital = pKingdom.capital;
                if (capital == null) return null;

                // 直接用城市中心坐标找大区（比 getTile 更稳）
                return AreaOfPosition(capital.city_center.x, capital.city_center.y);
            }
            catch { return null; }
        }

        /// <summary>按地图坐标找所在大区。</summary>
        private static GeoRegion.Area AreaOfPosition(float pX, float pY)
        {
            try
            {
                List<GeoRegion.Area> areas = GeoRegion.GetShared(GeoRegion.WorldLand());
                if (areas == null || areas.Count == 0) return null;

                // 用包围盒快速筛选 + 质心最近兜底
                int px = Mathf.RoundToInt(pX);
                int py = Mathf.RoundToInt(pY);

                GeoRegion.Area best = null;
                float bestD = float.MaxValue;

                foreach (GeoRegion.Area a in areas)
                {
                    if (a == null) continue;

                    // 碎片归宿主
                    GeoRegion.Area target = a;
                    if (target.isFragment)
                    {
                        if (target.owner == null) continue;
                        target = target.owner;
                    }

                    // 用质心距离（够用，且快）
                    float dx = target.centroidX - px;
                    float dy = target.centroidY - py;
                    float d = dx * dx + dy * dy;

                    if (d < bestD) { bestD = d; best = target; }
                }

                return best;
            }
            catch { return null; }
        }

        // ═══════════ 相邻判定 ═══════════

        /// <summary>
        /// 两个大区是否地理相邻。
        ///
        /// 做法：用较小的那个大区的格子，检查 8 邻域里有没有属于另一个大区的。
        /// 最多检查 20000 格，防止超大区拖慢。
        /// </summary>
        private static bool AreasAdjacent(GeoRegion.Area pA, GeoRegion.Area pB)
        {
            if (pA == null || pB == null) return false;
            if (pA.tiles == null || pB.tiles == null) return false;

            // 用半径的平方和快速预判（质心距离 > 半径和 × 2 → 不可能相邻）
            float dx = pA.centroidX - pB.centroidX;
            float dy = pA.centroidY - pB.centroidY;
            float dist = Mathf.Sqrt(dx * dx + dy * dy);

            float radiusA = Mathf.Sqrt(Mathf.Max(1, pA.land) / Mathf.PI);
            float radiusB = Mathf.Sqrt(Mathf.Max(1, pB.land) / Mathf.PI);

            if (dist > (radiusA + radiusB) * 2.5f) return false;

            // 精确检查：遍历较小的大区
            GeoRegion.Area small = pA.tiles.Count <= pB.tiles.Count ? pA : pB;
            GeoRegion.Area other = ReferenceEquals(small, pA) ? pB : pA;

            const int MAX_CHECKS = 20000;
            int checkedCount = 0;

            foreach (WorldTile t in small.tiles)
            {
                if (t == null) continue;

                WorldTile[] ns = t.neighboursAll;
                if (ns == null) continue;

                for (int i = 0; i < ns.Length; i++)
                {
                    WorldTile nb = ns[i];
                    if (nb == null) continue;
                    if (GeoRegion.FindAreaOfRaw(other, nb)) return true;
                }

                if (++checkedCount >= MAX_CHECKS) break;
            }

            return false;
        }

        /// <summary>2026-12-18：供 WarAmbitionSystem 预判——与 startWar 前缀同一口径，这国能否对那国宣战。</summary>
        public static bool CanDeclare(Kingdom pAttacker, Kingdom pDefender)
        {
            try
            {
                if (pAttacker == null || pDefender == null || ReferenceEquals(pAttacker, pDefender)) return false;
                if (pAttacker.data == null || pDefender.data == null) return false;
                if (IsEmperor(pAttacker)) return true;
                GeoRegion.Area aArea = AreaOfKingdom(pAttacker);
                GeoRegion.Area dArea = AreaOfKingdom(pDefender);
                if (aArea == null || dArea == null) return true;
                if (aArea.id == dArea.id) return true;
                return AreasAdjacent(aArea, dArea);
            }
            catch { return true; }
        }

        public static void Reset()
        {
            Checked = Blocked = 0;
        }
    }
}
