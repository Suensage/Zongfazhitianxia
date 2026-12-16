using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 需求5-C：补齐剩余的全图尺度判定。
    ///
    /// ═══ 补丁① QualifiesNow（P0，必修）═══
    ///
    /// 用途：正统之战的挑战者获胜后，判断它是否够格接手帝位。
    ///
    ///     // ResolveWarAward 里
    ///     bool claimed = QualifiesNow(challenger, year);
    ///     if (claimed) Claim(challenger, challenger_record, year, emperor_record);
    ///
    /// 问题：内部用 `LineageLedger.WorldLand()` 作分母（全图）。
    ///       只统一一个大区的挑战者全图占比远低于 40% →
    ///       **打赢了正统之战却当不上皇帝**，帝位空悬。
    ///
    /// 这是我们引入大区尺度后最明显的逻辑断裂。
    ///
    /// 修复：Postfix 翻案（与 Eligible 的做法一致）。
    ///       注意不能改参数 —— QualifiesNow(Kingdom, int) 的两个参数
    ///       是 kingdom 和 year，分母是方法内部临时变量。
    ///
    /// ═══ 补丁② 史官简报进度（P1）═══
    ///
    /// 用途：`WorldBriefingReport.EvaluateKingdom` 显示「距离称帝还差多少」。
    ///
    /// 问题：分母用全图 → 玩家在大区里已占 60%，简报却显示「进度 3%」。
    ///       显示与实际判定不符，非常困惑。
    ///
    /// 修复：Postfix 重算 `eval`，用大区口径。
    /// ═══
    /// </summary>
    internal static class ImperialScalePatch2
    {
        private static bool _patched;

        // 诊断
        public static int QualifiesNowChecks, QualifiesNowUpgraded;
        public static int BriefingChecks, BriefingUpgraded;

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            Type sys = ZfzBridge.FindType("Chinese_Name.lineage.ImperialSystem");
            if (sys == null)
            {
                ExtLog.Warn("ImperialScale2: 未找到 ImperialSystem");
                return;
            }

            // ── 补丁①：QualifiesNow ──
            try
            {
                MethodInfo target = ZfzBridge.FindMethod(sys, "QualifiesNow", 2);
                if (target != null)
                {
                    pHarmony.Patch(target,
                        postfix: new HarmonyMethod(typeof(ImperialScalePatch2), nameof(QualifiesNowPostfix)));
                    ExtLog.Info("ImperialScale2: 已挂载 QualifiesNow（胜者称帝改大区口径）");
                }
                else ExtLog.Warn("ImperialScale2: 未找到 QualifiesNow");
            }
            catch (Exception e)
            {
                ExtLog.Warn("ImperialScale2: QualifiesNow 挂载失败 " + e.Message);
            }

            // ── 补丁②：史官简报 ──
            try
            {
                Type report = ZfzBridge.FindType("Chinese_Name.debug.WorldBriefingReport");
                if (report != null)
                {
                    MethodInfo target = ZfzBridge.FindMethod(report, "EvaluateKingdom", 1);
                    if (target != null)
                    {
                        pHarmony.Patch(target,
                            postfix: new HarmonyMethod(typeof(ImperialScalePatch2), nameof(BriefingPostfix)));
                        ExtLog.Info("ImperialScale2: 已挂载 WorldBriefingReport.EvaluateKingdom（简报进度改大区口径）");
                    }
                    else ExtLog.Warn("ImperialScale2: 未找到 EvaluateKingdom");
                }
                else ExtLog.Warn("ImperialScale2: 未找到 WorldBriefingReport");
            }
            catch (Exception e)
            {
                ExtLog.Warn("ImperialScale2: EvaluateKingdom 挂载失败 " + e.Message);
            }

            _patched = true;
        }

        // ═══════════ 补丁①：QualifiesNow ═══════════

        /// <summary>
        /// QualifiesNow(Kingdom pKingdom, int pYear)
        ///
        /// 原方法用全图尺度判定。若为 false，尝试用大区尺度翻案。
        /// </summary>
        private static void QualifiesNowPostfix(Kingdom __0, int __1, ref bool __result)
        {
            if (__result) return;          // 原判定已通过

            try
            {
                QualifiesNowChecks++;

                Kingdom kingdom = __0;
                int year = __1;
                if (kingdom == null) return;

                if (!TryRegionQualifies(kingdom, year, out string why)) return;

                __result = true;
                QualifiesNowUpgraded++;

                ExtLog.Info($"ImperialScale2: 正统之战胜者按大区口径放行称帝 ({why})");
            }
            catch (Exception e)
            {
                ExtLog.Debug("ImperialScale2.QualifiesNowPostfix: " + e.Message);
            }
        }

        // ═══════════ 补丁②：史官简报 ═══════════

        /// <summary>
        /// EvaluateKingdom(long pKingdomId) —— Postfix 后重新用大区口径算一次进度。
        /// </summary>
        private static void BriefingPostfix(long __0, object __result)
        {
            try
            {
                if (__result == null) return;

                Kingdom kingdom = FindKingdom(__0);
                if (kingdom == null) return;

                List<GeoRegion.Area> areas = GetAreas();
                if (areas == null) return;

                GeoRegion.Area area = AreaOfCapital(kingdom, areas);
                if (area == null || area.land <= 0) return;

                BriefingChecks++;

                // 用反射重算 eval
                Type tStatus = __result.GetType();
                FieldInfo fiEval = tStatus.GetField("eval",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fiEval == null) return;

                object eval = fiEval.GetValue(__result);
                if (eval == null) return;

                // 直接改 eval 里的 worldLand / worldPop / ratio 字段
                Type tEval = eval.GetType();
                ConstBindingSet(tEval, eval, "worldLand", area.land);
                ConstBindingSet(tEval, eval, "worldPop", area.population);

                BriefingUpgraded++;

                if (BriefingUpgraded <= 3)
                {
                    ExtLog.Info($"ImperialScale2: 简报进度改用大区口径 [{area.name}] " +
                                $"陆地 {area.land} 人口 {area.population}");
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("ImperialScale2.BriefingPostfix: " + e.Message);
            }
        }

        private static void ConstBindingSet(Type pType, object pObj, string pName, int pValue)
        {
            try
            {
                FieldInfo f = pType.GetField(pName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null && f.FieldType == typeof(int)) f.SetValue(pObj, pValue);
            }
            catch { }
        }

        // ═══════════ 共用：大区口径判定 ═══════════

        /// <summary>
        /// 用大区口径判断某国当年是否够格称帝。
        /// 复用与 GeoRegionImperialPatch 相同的逻辑：
        ///   本国在首都大区内的陆地 / 大区陆地 ≥ 40%
        ///   本国在首都大区内的 人口 / 大区人口 ≥ 50%
        /// </summary>
        private static bool TryRegionQualifies(Kingdom pKingdom, int pYear, out string pWhy)
        {
            pWhy = null;

            List<GeoRegion.Area> areas = GetAreas();
            if (areas == null || areas.Count == 0) { pWhy = "无大区数据"; return false; }

            GeoRegion.Area area = AreaOfCapital(pKingdom, areas);
            if (area == null) { pWhy = "首都无大区"; return false; }
            if (area.land <= 0) { pWhy = "大区无陆地"; return false; }

            // 本国在大区内的份额
            int land = GeoRegion.RealmLandInArea(pKingdom, area);
            int pop = GeoRegion.RealmPopulationInArea(pKingdom, area);

            if (land <= 0) { pWhy = "本国在大区内无陆地"; return false; }

            float landRatio = (float)land / area.land;

            // 陆地 ≥ 40%
            if (landRatio < GeoRegion.IMPERIAL_LAND_RATIO)
            {
                pWhy = $"陆地 {land}/{area.land} = {landRatio:P1} < 40%";
                return false;
            }

            // 人口 ≥ 50%（若大区人口不可考则跳过）
            if (area.population > 0)
            {
                float popRatio = (float)pop / area.population;
                if (popRatio < GeoRegion.IMPERIAL_POP_RATIO)
                {
                    pWhy = $"人口 {pop}/{area.population} = {popRatio:P1} < 50%";
                    return false;
                }
                pWhy = $"[{area.name}] 陆地 {landRatio:P1} 人口 {popRatio:P1}";
            }
            else
            {
                pWhy = $"[{area.name}] 陆地 {landRatio:P1}（人口不可考）";
            }

            return true;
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

        private static Kingdom FindKingdom(long pId)
        {
            try
            {
                if (World.world == null || World.world.kingdoms == null) return null;
                return World.world.kingdoms.get(pId);
            }
            catch { return null; }
        }
    }
}
