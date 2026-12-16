using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 需求5-B：把失鼎判定与正统之战判定降到「大区」尺度。
    ///
    /// ═══ 解决的两个矛盾 ═══
    ///
    /// 矛盾② 失鼎用全图尺度
    ///
    ///     本体 UpdateMandate:
    ///         ratio = RealmLand(emperor) / worldLand
    ///         如果 ratio &lt; 0.35 → 失鼎
    ///
    ///     但我们让「统一一个大区」即可称帝。
    ///     大区约占全图 1/25~1/10，统一它的国家在全图只占 2%~8%，
    ///     **远低于 35%** —— 称帝当年就显示「失鼎」，非常荒谬。
    ///
    ///     修复：Prefix 把 `pWorldLand` 换成「首都所在大区的陆地」。
    ///           于是 ratio 变成「本国在大区内的份额」，与称帝口径一致。
    ///
    /// 矛盾③ 正统之战不判地理相邻
    ///
    ///     本体 StartOrthodoxWar 不检查两国是否相邻，
    ///     只要对方 Eligible 就强制开战。
    ///
    ///     多帝时代，大区 A 的皇帝与大区 B 的国家地理上可能隔着大海，
    ///     战争打不起来 → war 永不结束 → imperialWarId &gt;= 0
    ///     → Annual 里 `if (warId >= 0) return` → 皇帝永久卡死。
    ///
    ///     修复：Prefix 检查双方首都是否在同一大区或相邻大区，
    ///           不相邻则直接 return false 跳过开战。
    /// ═══
    /// </summary>
    internal static class ImperialScalePatch
    {
        private static bool _patched;

        // 诊断
        public static int MandateChecks, MandateRegionScaled;
        public static int WarChecks, WarBlockedByGeography;

        /// <summary>是否启用大区尺度的失鼎判定。</summary>
        public static bool RegionScaleMandate = true;

        /// <summary>
        /// 是否限制正统之战只在同区/邻区之间发生。
        ///
        /// ★ 已关闭：改由 WarRegionRestriction 统一处理（覆盖所有宣战入口，
        ///   不只正统之战）。两者叠加会造成重复判定与重复日志。
        /// </summary>
        public static bool RequireAdjacentWar = true;

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            Type sys = ZfzBridge.FindType("Chinese_Name.lineage.ImperialSystem");
            if (sys == null)
            {
                ExtLog.Warn("ImperialScale: 未找到 ImperialSystem");
                return;
            }

            // ── 补丁①：失鼎尺度 ──
            try
            {
                MethodInfo target = ZfzBridge.FindMethod(sys, "UpdateMandate", 4);
                if (target != null)
                {
                    pHarmony.Patch(target,
                        prefix: new HarmonyMethod(typeof(ImperialScalePatch), nameof(MandatePrefix)));
                    ExtLog.Info("ImperialScale: 已挂载 UpdateMandate（失鼎改大区尺度）");
                }
                else ExtLog.Warn("ImperialScale: 未找到 UpdateMandate");
            }
            catch (Exception e)
            {
                ExtLog.Warn("ImperialScale: UpdateMandate 挂载失败 " + e.Message);
            }

            // ── 补丁②：正统之战地理限制 ──
            try
            {
                MethodInfo target = ZfzBridge.FindMethod(sys, "StartOrthodoxWar", 4);
                if (target != null)
                {
                    pHarmony.Patch(target,
                        prefix: new HarmonyMethod(typeof(ImperialScalePatch), nameof(WarPrefix)));
                    ExtLog.Info("ImperialScale: 已挂载 StartOrthodoxWar（加地理相邻限制）");
                }
                else ExtLog.Warn("ImperialScale: 未找到 StartOrthodoxWar");
            }
            catch (Exception e)
            {
                ExtLog.Warn("ImperialScale: StartOrthodoxWar 挂载失败 " + e.Message);
            }

            _patched = true;
        }

        // ═══════════ 补丁①：失鼎改大区尺度 ═══════════

        /// <summary>
        /// UpdateMandate(Kingdom emperor, CountryRecord record, int worldLand, int year)
        ///
        /// 把 worldLand 换成首都所在大区的陆地面积。
        /// </summary>
        private static void MandatePrefix(Kingdom __0, ref int __2)
        {
            if (!RegionScaleMandate) return;

            try
            {
                MandateChecks++;

                Kingdom emperor = __0;
                if (emperor == null) return;

                List<GeoRegion.Area> areas = GetAreas();
                if (areas == null || areas.Count == 0) return;

                GeoRegion.Area area = AreaOfCapital(emperor, areas);
                if (area == null || area.land <= 0) return;

                // 用大区陆地代替全图陆地
                __2 = area.land;
                MandateRegionScaled++;

                if (MandateRegionScaled <= 5 || MandateRegionScaled % 100 == 0)
                {
                    ExtLog.Info($"ImperialScale: 失鼎判定改用大区口径 [{area.name}] 陆地 {area.land} 格" +
                                $"（原全图）");
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("ImperialScale.MandatePrefix: " + e.Message);
            }
        }

        // ═══════════ 补丁②：正统之战地理限制 ═══════════

        /// <summary>
        /// StartOrthodoxWar(Kingdom emperor, CountryRecord emperorRecord,
        ///                 Kingdom challenger, CountryRecord challengerRecord)
        ///
        /// 若两国首都既不在同一大区、也不在相邻大区，则不发动战争。
        /// </summary>
        private static bool WarPrefix(Kingdom __0, Kingdom __2)
        {
            if (!RequireAdjacentWar) return true;

            try
            {
                WarChecks++;

                Kingdom emperor = __0;
                Kingdom challenger = __2;
                if (emperor == null || challenger == null) return true;

                List<GeoRegion.Area> areas = GetAreas();
                if (areas == null || areas.Count == 0) return true;

                GeoRegion.Area ea = AreaOfCapital(emperor, areas);
                GeoRegion.Area ca = AreaOfCapital(challenger, areas);

                if (ea == null || ca == null) return true;   // 判定不了就放行

                // ═══ 正统之战只允许在同一大区内爆发 ═══
                //
                // 设计前提：每个大区可以有自己的皇帝（多帝并存）。
                // 「二帝争正统」只在同一大区内部才有意义——那是同一个天命下的争夺者。
                // 跨大区的两个皇帝各据一方，不应立刻开战。
                //
                // 原版是全图只有一帝，所以任何第二个合格国家都会开战；
                // 降级到大区尺度后这个判据必须跟着收紧。
                if (ea.id == ca.id) return true;

                WarBlockedByGeography++;
                if (WarBlockedByGeography <= 5 || WarBlockedByGeography % 50 == 0)
                {
                    ExtLog.Info($"ImperialScale: 阻止正统之战 —— [{ca.name}] 的 {challenger.name} " +
                                $"与 [{ea.name}] 的 {emperor.name} 不在同一大区（累计 {WarBlockedByGeography} 次）");
                }
                return false;
            }
            catch (Exception e)
            {
                ExtLog.Debug("ImperialScale.WarPrefix: " + e.Message);
                return true;
            }
        }

        // ═══════════ 工具 ═══════════

        private static List<GeoRegion.Area> GetAreas()
        {
            try
            {
                List<GeoRegion.Area> a = GeoRegionMapPainter.Areas;
                if (a != null && a.Count > 0) return a;
            }
            catch { }
            return null;
        }

        private static GeoRegion.Area AreaOfCapital(Kingdom pKingdom, List<GeoRegion.Area> pAreas)
        {
            try
            {
                City cap = pKingdom.capital;
                if (cap == null) return null;
                WorldTile tile = cap.getTile();
                if (tile == null) return null;

                GeoRegion.Area area = GeoRegion.FindAreaOf(pAreas, tile);
                if (area == null) return null;
                if (area.isFragment) area = area.owner;
                return area;
            }
            catch { return null; }
        }

        /// <summary>
        /// 两个大区是否地理相邻。
        ///
        /// 做法：把较小的那个大区的边界格拿出来，
        ///       检查它的 8 邻域里有没有属于另一个大区的格子。
        /// 为性能考虑，最多检查 20000 个边界格。
        /// </summary>
        private static bool AreasAdjacent(GeoRegion.Area pA, GeoRegion.Area pB)
        {
            if (pA == null || pB == null) return false;
            if (pA.tiles == null || pB.tiles == null) return false;

            // 用较小的大区做遍历
            GeoRegion.Area small = pA.tiles.Count <= pB.tiles.Count ? pA : pB;
            GeoRegion.Area other = ReferenceEquals(small, pA) ? pB : pA;

            const int MAX_CHECKS = 20000;
            int checked_ = 0;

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

                if (++checked_ >= MAX_CHECKS) break;
            }

            return false;
        }
    }
}
