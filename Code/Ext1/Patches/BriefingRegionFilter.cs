using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 需求6：史官简报的「大区筛选」。
    ///
    /// ═══ 功能 ═══
    ///
    /// 在史官简报窗口右上角加一个下拉按钮：
    ///   默认「全部」 → 显示全世界
    ///   选中某大区 → 只显示与该大区相关的内容
    ///
    /// 四个页签都受影响：
    ///   天命（currentEmpire / contenders）
    ///   危局（alerts）
    ///   奇人（prodigies）
    ///   大事（recentEvents）
    ///
    /// ═══ 实现方式 ═══
    ///
    /// 不去改本体的 UI 代码（116 处引用，改坏一处整个窗口就废了），
    /// 而是用 Harmony 在数据层过滤：
    ///
    ///   `WorldBriefingReport.BuildSnapshot` 返回后，
    ///   按「首都所在大区」筛掉不属于选中大区的国家。
    ///
    /// 这样：
    ///   · 本体的 UI 渲染逻辑完全不动
    ///   · 只改 snapshot 内容
    ///   · 四个页签自动全部生效
    ///
    /// UI 按钮由我们自己在窗口头部创建（见 CreateFilterButton）。
    /// ═══
    /// </summary>
    internal static class BriefingRegionFilter
    {
        private static bool _patched;

        /// <summary>当前选中的大区：null = 全部。</summary>
        private static GeoRegion.Area _selectedArea;

        /// <summary>可选的大区列表（主体大区）。</summary>
        private static readonly List<GeoRegion.Area> _choices = new List<GeoRegion.Area>();

        /// <summary>筛选按钮的引用（由 UI 侧创建后回填）。</summary>
        internal static Text ButtonLabel;
        internal static GameObject PopupRoot;

        private static bool _filterInstalledLastYear = false;
        private static int _lastFilterYear = int.MinValue;

        public static bool HasFilter { get { return _selectedArea != null; } }
        public static string SelectedName { get { return _selectedArea != null ? _selectedArea.name : null; } }

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            Type report = ZfzBridge.FindType("Chinese_Name.debug.WorldBriefingReport");
            if (report == null)
            {
                ExtLog.Warn("BriefingFilter: 未找到 WorldBriefingReport");
                return;
            }

            MethodInfo target = ZfzBridge.FindMethod(report, "BuildSnapshot", 3);
            if (target == null)
            {
                ExtLog.Warn("BriefingFilter: 未找到 BuildSnapshot");
                return;
            }

            try
            {
                pHarmony.Patch(target,
                    postfix: new HarmonyMethod(typeof(BriefingRegionFilter), nameof(SnapshotPostfix)));
                _patched = true;
                ExtLog.Info("BriefingFilter: 已挂载 BuildSnapshot（按大区过滤）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("BriefingFilter: 挂载失败 " + e.Message);
            }
        }

        // ═══════════ 数据过滤 ═══════════

        /// <summary>
        /// BuildSnapshot 之后：若选了某大区，把不属于该大区的条目移除。
        /// </summary>
        private static void SnapshotPostfix(object __result)
        {
            if (__result == null) return;
            if (_selectedArea == null) return;     // 全部，不过滤

            try
            {
                List<GeoRegion.Area> areas = GetAreas();
                if (areas == null) return;

                Type tSnap = __result.GetType();
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                // ── 用大区数据替换「世界总量」，让进度条显示大区口径 ──
                SetInt(tSnap, __result, "worldLand", _selectedArea.land);
                int pop = GeoRegion.EnsurePopulation(_selectedArea);
                if (pop > 0) SetInt(tSnap, __result, "worldPop", pop);

                // ── 过滤 currentEmpire ──
                object curEmp = GetField(tSnap, __result, "currentEmpire");
                if (curEmp != null && !KingdomInArea(curEmp, areas))
                {
                    SetField(tSnap, __result, "currentEmpire", null);
                }

                // ── 过滤三个列表 ──
                FilterList(tSnap, __result, "contenders", areas);
                FilterList(tSnap, __result, "alerts", areas);
                FilterList(tSnap, __result, "prodigies", areas);
                FilterList(tSnap, __result, "recentEvents", areas);
            }
            catch (Exception e)
            {
                ExtLog.Debug("BriefingFilter.SnapshotPostfix: " + e.Message);
            }
        }

        /// <summary>过滤列表字段：只保留属于选中大区的条目。</summary>
        private static void FilterList(Type pType, object pSnapshot, string pFieldName, List<GeoRegion.Area> pAreas)
        {
            try
            {
                var list = GetField(pType, pSnapshot, pFieldName) as System.Collections.IList;
                if (list == null || list.Count == 0) return;

                // 倒序删除
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    object item = list[i];
                    if (item == null) { list.RemoveAt(i); continue; }

                    long kid = GetKingdomIdOf(item);
                    if (kid < 0) { list.RemoveAt(i); continue; }   // 找不到国家的，一并移除

                    if (!KingdomInArea(kid, pAreas)) list.RemoveAt(i);
                }
            }
            catch { }
        }

        /// <summary>从任意条目里提取 kingdomId。</summary>
        private static long GetKingdomIdOf(object pItem)
        {
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            Type t = pItem.GetType();

            // 尝试常见字段名
            foreach (string n in new[] { "kingdomId", "CountryId", "countryId" })
            {
                try
                {
                    FieldInfo f = t.GetField(n, F);
                    if (f != null && (f.FieldType == typeof(long) || f.FieldType == typeof(int)))
                        return Convert.ToInt64(f.GetValue(pItem));

                    PropertyInfo pi = t.GetProperty(n, F);
                    if (pi != null && (pi.PropertyType == typeof(long) || pi.PropertyType == typeof(int)))
                        return Convert.ToInt64(pi.GetValue(pItem, null));
                }
                catch { }
            }

            // 退回：从 eval 里找
            try
            {
                object eval = GetField(t, pItem, "eval");
                if (eval != null)
                {
                    Type te = eval.GetType();
                    FieldInfo f = te.GetField("kingdomId", F);
                    if (f != null) return Convert.ToInt64(f.GetValue(eval));
                }
            }
            catch { }

            return -1L;
        }

        /// <summary>某国是否在选中大区内（按首都）。</summary>
        private static bool KingdomInArea(object pStatus, List<GeoRegion.Area> pAreas)
        {
            long kid = GetKingdomIdOf(pStatus);
            if (kid < 0) return false;
            return KingdomInArea(kid, pAreas);
        }

        private static bool KingdomInArea(long pKingdomId, List<GeoRegion.Area> pAreas)
        {
            try
            {
                if (World.world == null || World.world.kingdoms == null) return false;
                Kingdom k = World.world.kingdoms.get(pKingdomId);
                if (k == null) return false;
                return KingdomInArea(k, pAreas);
            }
            catch { return false; }
        }

        private static bool KingdomInArea(Kingdom pKingdom, List<GeoRegion.Area> pAreas)
        {
            try
            {
                if (pKingdom == null) return false;

                City cap = pKingdom.capital;
                if (cap == null)
                {
                    // 无首都（已亡国）：放宽，让它留在列表里
                    return true;
                }

                WorldTile tile = cap.getTile();
                if (tile == null) return true;

                GeoRegion.Area area = GeoRegion.FindAreaOf(pAreas, tile);
                if (area == null) return false;
                if (area.isFragment) area = area.owner;

                return area != null && area.id == _selectedArea.id;
            }
            catch { return false; }
        }

        // ═══════════ 选择器 ═══════════

        /// <summary>切换筛选：null 表示全部。</summary>
        public static void Select(GeoRegion.Area pArea)
        {
            _selectedArea = pArea;

            // 更新按钮文字
            try
            {
                if (ButtonLabel != null)
                {
                    ButtonLabel.text = pArea != null ? pArea.name : "全部";
                }
            }
            catch { }

            ExtLog.Info("BriefingFilter: 切换到 " + (pArea != null ? pArea.name : "全部"));
        }

        /// <summary>构建可选列表（主体大区，按面积降序）。</summary>
        public static List<GeoRegion.Area> BuildChoices()
        {
            _choices.Clear();

            List<GeoRegion.Area> areas = GetAreas();
            if (areas == null) return _choices;

            foreach (GeoRegion.Area a in areas)
            {
                if (a == null || a.isFragment) continue;
                if (string.IsNullOrEmpty(a.name)) continue;
                _choices.Add(a);
            }

            _choices.Sort((x, y) => y.land.CompareTo(x.land));
            return _choices;
        }

        public static List<GeoRegion.Area> Choices { get { return _choices; } }

        /// <summary>换世界时重置筛选。</summary>
        public static void Reset()
        {
            _selectedArea = null;
            _choices.Clear();
            try { if (ButtonLabel != null) ButtonLabel.text = "全部"; } catch { }
            try { if (PopupRoot != null) UnityEngine.Object.Destroy(PopupRoot); } catch { }
            PopupRoot = null;
        }

        // ═══════════ 反射工具 ═══════════

        private static object GetField(Type pType, object pObj, string pName)
        {
            try
            {
                FieldInfo f = pType.GetField(pName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f != null ? f.GetValue(pObj) : null;
            }
            catch { return null; }
        }

        private static void SetField(Type pType, object pObj, string pName, object pValue)
        {
            try
            {
                FieldInfo f = pType.GetField(pName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) f.SetValue(pObj, pValue);
            }
            catch { }
        }

        private static void SetInt(Type pType, object pObj, string pName, int pValue)
        {
            try
            {
                FieldInfo f = pType.GetField(pName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null && f.FieldType == typeof(int)) f.SetValue(pObj, pValue);
            }
            catch { }
        }

        private static List<GeoRegion.Area> GetAreas()
        {
            try
            {
                // 始终取按当前世界校验过的共享大区；旧档重载后 Painter.Areas 可能是旧图残留。
                GeoRegionMapPainter.EnsureWorldConsistent("BriefingFilter");
                List<GeoRegion.Area> a = GeoRegion.GetShared(GeoRegion.WorldLand());
                if (a != null && a.Count > 0) return a;
            }
            catch { }
            return null;
        }
    }
}
