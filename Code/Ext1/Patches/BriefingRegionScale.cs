using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 需求13：史官简报刊「天命」页签改为大区口径 + 多帝并存。
    ///
    /// ═══ 要解决的问题 ═══
    ///
    ///   ① 只显示一个皇帝 —— 本体 BuildSnapshot 只留 kingdomId 最小的那位
    ///   ② 进度条写的是原版世界口径（land/世界陆地、pop/世界人口）
    ///   ③ 竞逐排名按原版 ImperialProgressCore.CompareContenders（世界占比）
    ///
    /// ═══ 做法 ═══
    ///
    /// 挂在 WorldBriefingReport.BuildSnapshot 的 Postfix，直接改 snapshot 里的数据：
    ///
    ///   · 重建 empires 列表 —— 以「实际 regime==1 的国家」为准，
    ///     不看本体只挑了一个的结果。
    ///   · 每个国家的 eval 换成大区口径：
    ///       worldLand → 首都所在大区的陆地
    ///       worldPop  → 该大区人口
    ///       land      → 该国在大区内的陆地
    ///       pop       → 该国在大区内的人口
    ///       landRatio / popRatio 按上面重算
    ///   · contenders 按「大区陆地占比」降序重排，截前 5。
    ///   · empires 同样按占比降序，第一位成为 currentEmpire。
    ///
    /// 本体 UI 只负责排版，不需要再改。
    /// ═══
    /// </summary>
    internal static class BriefingRegionScale
    {
        private static bool _patched;

        // 诊断
        public static int Rebuilt, Rescaled;

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            try
            {
                Type t = ZfzBridge.FindType("Chinese_Name.debug.WorldBriefingReport");
                if (t == null) { ExtLog.Warn("BriefingScale: 未找到 WorldBriefingReport"); return; }

                MethodInfo m = t.GetMethod("BuildSnapshot",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                if (m == null) { ExtLog.Warn("BriefingScale: 未找到 BuildSnapshot"); return; }

                pHarmony.Patch(m,
                    postfix: new HarmonyMethod(typeof(BriefingRegionScale), nameof(SnapshotPostfix)));

                _patched = true;
                ExtLog.Info("BriefingScale: 已挂 BuildSnapshot（多帝 + 大区口径 + 占比排名）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("BriefingScale: 挂载失败 " + e.Message);
            }
        }

        // ═══════════ 主入口 ═══════════

        private static void SnapshotPostfix(object __result)
        {
            if (__result == null) return;

            try
            {
                // 旧档重载后先校验世界身份；不能直接信任 Painter 的跨档缓存。
                // GetShared 自带地形指纹失效，Painter.Areas 可能还是上一张新开图的划分。
                GeoRegionMapPainter.EnsureWorldConsistent("BriefingScale");
                List<GeoRegion.Area> areas = GeoRegion.GetShared(GeoRegion.WorldLand());
                if (areas == null || areas.Count == 0) return;

                Type tSnap = __result.GetType();
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                // ── 1. 按大区重算每个国家 ──
                var empires = GetList(tSnap, __result, "empires");
                var contenders = GetList(tSnap, __result, "contenders");

                var all = new List<object>();
                if (empires != null) foreach (object o in empires) if (o != null) all.Add(o);
                if (contenders != null) foreach (object o in contenders) if (o != null) all.Add(o);

                var ranked = new List<Ranked>();
                foreach (object st in all)
                {
                    Ranked r = Rescale(st, areas);
                    if (r != null) ranked.Add(r);
                }

                if (ranked.Count == 0) return;

                // ── 2. 重建 empires：以实际 regime==1 为准 ──
                var newEmpires = new List<object>();
                var newContenders = new List<object>();

                // 先补齐「本轮还没进 snapshot」的皇帝
                AddMissingEmpires(ranked, areas);

                foreach (Ranked r in ranked)
                {
                    if (r.isEmpire) newEmpires.Add(r.status);
                    else newContenders.Add(r.status);
                }

                // ── 3. 排序：大区陆地占比降序，同占比看人口占比 ──
                Comparison<Ranked> cmp = (a, b) =>
                {
                    int v = b.landRatio.CompareTo(a.landRatio);
                    if (v != 0) return v;
                    v = b.popRatio.CompareTo(a.popRatio);
                    if (v != 0) return v;
                    return a.kingdomId.CompareTo(b.kingdomId);
                };

                var empRanked = new List<Ranked>();
                foreach (Ranked r in ranked) if (r.isEmpire) empRanked.Add(r);
                empRanked.Sort(cmp);

                var conRanked = new List<Ranked>();
                foreach (Ranked r in ranked) if (!r.isEmpire) conRanked.Add(r);
                conRanked.Sort(cmp);

                // ── 4. 写回 snapshot ──
                if (empires != null)
                {
                    empires.Clear();
                    foreach (Ranked r in empRanked) empires.Add(r.status);
                }

                if (contenders != null)
                {
                    contenders.Clear();
                    for (int i = 0; i < conRanked.Count && i < 5; i++)
                        contenders.Add(conRanked[i].status);
                }

                // currentEmpire = 占比最大的那位（兼容旧代码）
                if (empRanked.Count > 0)
                    SetField(tSnap, __result, "currentEmpire", empRanked[0].status);

                Rebuilt++;

                if (Rebuilt <= 3)
                {
                    var sb = new StringBuilder();
                    sb.Append($"BriefingScale: 帝 {empRanked.Count} 位 [");
                    for (int i = 0; i < empRanked.Count; i++)
                    {
                        if (i > 0) sb.Append(" / ");
                        sb.Append(empRanked[i].label);
                    }
                    sb.Append("] 竞逐 ");
                    sb.Append(conRanked.Count);
                    sb.Append(" 国");
                    ExtLog.Info(sb.ToString());
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("BriefingScale.SnapshotPostfix: " + e.Message);
            }
        }

        // ═══════════ 重算单个国家 ═══════════

        private sealed class Ranked
        {
            public object status;
            public long kingdomId;
            public bool isEmpire;
            public float landRatio, popRatio;
            public string label;
        }

        private static Ranked Rescale(object pStatus, List<GeoRegion.Area> pAreas)
        {
            try
            {
                Type t = pStatus.GetType();
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                FieldInfo fiId = t.GetField("kingdomId", F);
                FieldInfo fiEval = t.GetField("eval", F);
                FieldInfo fiName = t.GetField("kingdomName", F);
                if (fiId == null || fiEval == null) return null;

                long kid = Convert.ToInt64(fiId.GetValue(pStatus));
                object eval = fiEval.GetValue(pStatus);
                if (eval == null) return null;

                Kingdom kingdom = FindKingdom(kid);
                if (kingdom == null) return null;

                // 国家种类（农耕/游牧）→ 史官简报卡片显示
                try
                {
                    SetField(t, pStatus, "stateKind",
                        ZongFaZhiExt.States.StateKindSystem.Label(ZongFaZhiExt.States.StateKindSystem.GetKind(kingdom)));
                }
                catch { }

                GeoRegion.Area area = AreaOfCapital(kingdom, pAreas);
                if (area == null || area.land <= 0) return null;

                int realmLand = GeoRegion.RealmLandInArea(kingdom, area);
                int areaLand = area.land;
                int realmPop = GeoRegion.RealmPopulationInArea(kingdom, area);
                int areaPop = GeoRegion.AreaSapientPopulation(area);

                float landRatio = areaLand > 0 ? (float)realmLand / areaLand : 0f;
                float popRatio = areaPop > 0 ? (float)realmPop / areaPop : 0f;

                // 写回 eval（全是大区口径）
                SetInt(eval, "worldLand", areaLand);
                if (areaPop > 0) SetInt(eval, "worldPop", areaPop);
                SetInt(eval, "land", realmLand);
                SetInt(eval, "pop", realmPop);
                SetFloat(eval, "landRatio", landRatio);
                SetFloat(eval, "popRatio", popRatio);

                // 大区口径下是否合格（用于候选标记）
                float landTarget = ReadFloat(eval, "landTargetRatio", 0.40f);
                float popTarget = ReadFloat(eval, "popTargetRatio", 0.50f);

                bool landOk = landRatio >= landTarget;
                bool popOk = areaPop <= 0 || popRatio >= popTarget;

                // 只有「没当过皇帝」的才需要重判合格；皇帝保持原样
                bool isEmpire = ReadBool(eval, "isEmpire");
                if (!isEmpire)
                    SetBool(eval, "qualifies", landOk && popOk);

                Rescaled++;

                string nm = fiName != null ? (fiName.GetValue(pStatus) as string) : null;

                return new Ranked
                {
                    status = pStatus,
                    kingdomId = kid,
                    isEmpire = isEmpire,
                    landRatio = landRatio,
                    popRatio = popRatio,
                    label = $"{nm ?? "?"} {landRatio:P0}/{popRatio:P0}"
                };
            }
            catch (Exception e)
            {
                ExtLog.Debug("BriefingScale.Rescale: " + e.Message);
                return null;
            }
        }

        // ═══════════ 补齐漏掉的皇帝 ═══════════

        /// <summary>
        /// snapshot 里只收了 status.eval.isEmpire 的国家。
        /// 若某位皇帝因为 eval 判定被归到 contenders 或根本没进来，
        /// 这里按实际 regime 补一次。
        /// </summary>
        private static void AddMissingEmpires(List<Ranked> pRanked, List<GeoRegion.Area> pAreas)
        {
            try
            {
                var seen = new HashSet<long>();
                foreach (Ranked r in pRanked) seen.Add(r.kingdomId);

                if (World.world == null || World.world.kingdoms == null) return;

                foreach (Kingdom k in World.world.kingdoms.list)
                {
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt() || !k.isAlive() || k.wild || !k.isCiv()) continue; } catch { continue; }

                    long kid = k.getID();
                    if (seen.Contains(kid)) continue;

                    object rec = ImperialBridge.GetRecord(kid);
                    if (rec == null || ImperialBridge.GetRegime(rec) != 1) continue;

                    // 它是皇帝但没进 snapshot —— 造一个 status
                    object status = CreateStatus(k, pAreas);
                    if (status == null) continue;

                    Ranked r = Rescale(status, pAreas);
                    if (r == null) continue;

                    r.isEmpire = true;
                    pRanked.Add(r);
                    seen.Add(kid);
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("BriefingScale.AddMissingEmpires: " + e.Message);
            }
        }

        /// <summary>用本体自己的 ImperialKingdomStatus 类型造一个。</summary>
        private static object CreateStatus(Kingdom pKingdom, List<GeoRegion.Area> pAreas)
        {
            try
            {
                Type tStatus = ZfzBridge.FindType("Chinese_Name.debug.ImperialKingdomStatus");
                Type tEval = ZfzBridge.FindType("Chinese_Name.debug.ImperialProgressEval");
                if (tStatus == null || tEval == null) return null;

                object status = Activator.CreateInstance(tStatus, true);
                object eval = Activator.CreateInstance(tEval, true);

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                tStatus.GetField("kingdomId", F)?.SetValue(status, pKingdom.getID());
                tStatus.GetField("kingdomName", F)?.SetValue(status, pKingdom.name ?? string.Empty);
                tStatus.GetField("alive", F)?.SetValue(status, true);
                tStatus.GetField("eval", F)?.SetValue(status, eval);

                GeoRegion.Area area = AreaOfCapital(pKingdom, pAreas);
                tEval.GetField("kingdomId", F)?.SetValue(eval, pKingdom.getID());
                tEval.GetField("isEmpire", F)?.SetValue(eval, true);
                tEval.GetField("year", F)?.SetValue(eval, Date.getCurrentYear());
                if (area != null) tEval.GetField("worldLand", F)?.SetValue(eval, area.land);

                return status;
            }
            catch (Exception e)
            {
                ExtLog.Debug("BriefingScale.CreateStatus: " + e.Message);
                return null;
            }
        }

        // ═══════════ 工具 ═══════════

        private static GeoRegion.Area AreaOfCapital(Kingdom pKingdom, List<GeoRegion.Area> pAreas)
        {
            try
            {
                City capital = pKingdom.capital;
                if (capital == null) return null;

                WorldTile tile = capital.getTile();
                if (tile == null) return null;

                GeoRegion.Area area = GeoRegion.FindAreaOf(pAreas, tile);
                if (area == null) return null;

                if (area.isFragment && area.owner != null) return area.owner;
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

        private static IList GetList(Type pType, object pObj, string pField)
        {
            try
            {
                FieldInfo f = pType.GetField(pField,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f?.GetValue(pObj) as IList;
            }
            catch { return null; }
        }

        private static void SetField(Type pType, object pObj, string pField, object pValue)
        {
            try
            {
                FieldInfo f = pType.GetField(pField,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                f?.SetValue(pObj, pValue);
            }
            catch { }
        }

        private static void SetInt(object pObj, string pField, int pValue)
        {
            try
            {
                FieldInfo f = pObj.GetType().GetField(pField,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null && f.FieldType == typeof(int)) f.SetValue(pObj, pValue);
            }
            catch { }
        }

        private static void SetFloat(object pObj, string pField, float pValue)
        {
            try
            {
                FieldInfo f = pObj.GetType().GetField(pField,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null && f.FieldType == typeof(float)) f.SetValue(pObj, pValue);
            }
            catch { }
        }

        private static void SetBool(object pObj, string pField, bool pValue)
        {
            try
            {
                FieldInfo f = pObj.GetType().GetField(pField,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null && f.FieldType == typeof(bool)) f.SetValue(pObj, pValue);
            }
            catch { }
        }

        private static float ReadFloat(object pObj, string pField, float pDefault)
        {
            try
            {
                FieldInfo f = pObj.GetType().GetField(pField,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null && f.FieldType == typeof(float)) return (float)f.GetValue(pObj);
            }
            catch { }
            return pDefault;
        }

        private static bool ReadBool(object pObj, string pField)
        {
            try
            {
                FieldInfo f = pObj.GetType().GetField(pField,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null && f.FieldType == typeof(bool)) return (bool)f.GetValue(pObj);
            }
            catch { }
            return false;
        }

        public static void Reset()
        {
            Rebuilt = Rescaled = 0;
        }
    }
}
