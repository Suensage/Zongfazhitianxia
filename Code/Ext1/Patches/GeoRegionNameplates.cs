using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 大区地图名牌 —— 复用游戏的原生名牌预制体。
    ///
    /// ═══ 前几版失败的原因 ═══
    ///
    ///   v1  TextMesh + SpriteRenderer  → 游戏自定义渲染管线不认默认文字材质，不可见
    ///   v2  IMGUI（GUI.Label + OnGUI） → OnGUI 从未执行（依赖的 GameObject/Canvas 状态不可靠）
    ///
    /// ═══ v3：直接实例化游戏的 NameplateText 预制体 ═══
    ///
    /// 从 NameplateManager.createNew() 的反编译结果得知正确用法：
    ///
    ///     NameplateText nt = Instantiate(manager.prefab, manager.transform);
    ///     nt.newNameplate(manager, "map text {N}");
    ///
    /// 这样得到的名牌：
    ///   · 自带游戏的字体、材质、投影逻辑
    ///   · 自动处理世界坐标 → 屏幕坐标
    ///   · 观感与原版国家名牌**完全一致**
    ///
    /// 只用反射读取 manager.prefab 字段，其余走公开 API。
    /// ═══
    /// </summary>
    internal static class GeoRegionNameplates
    {
        private static readonly List<NameplateText> _own = new List<NameplateText>();

        /// <summary>名牌 → 它代表的大区（每帧更新位置用）。</summary>
        private static readonly List<GeoRegion.Area> _ownArea = new List<GeoRegion.Area>();

        private static readonly List<NameplateText> _suppressed = new List<NameplateText>();
        private static bool _visible;

        public static bool IsVisible { get { return _visible; } }
        public static int LabelCount { get { return _own.Count; } }

        private static FieldInfo _fiPrefab;
        private static FieldInfo _fiActive;
        private static MethodInfo _miNewNameplate;
        private static MethodInfo _miSetText;
        private static bool _ready;

        private static void Prepare()
        {
            if (_ready) return;
            _ready = true;
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            try { _fiPrefab = typeof(NameplateManager).GetField("prefab", F); }
            catch { }
            try { _fiActive = typeof(NameplateManager).GetField("_active", F); }
            catch { }
            try { _miNewNameplate = typeof(NameplateText).GetMethod("newNameplate", F); }
            catch { }
            try { _miSetText = typeof(NameplateText).GetMethod("setText", F); }
            catch { }

            ExtLog.Info($"GeoRegionNameplates 反射: prefab={_fiPrefab != null}, " +
                        $"active={_fiActive != null}, newNameplate={_miNewNameplate != null}, setText={_miSetText != null}");
        }

        private static NameplateManager FindManager()
        {
            try
            {
                NameplateManager[] all = UnityEngine.Object.FindObjectsOfType<NameplateManager>();
                if (all != null && all.Length > 0) return all[0];
            }
            catch { }
            return null;
        }

        // ═══════════ 显示 ═══════════

        public static void Show(List<GeoRegion.Area> pAreas)
        {
            Prepare();
            HideInternal();

            if (pAreas == null || pAreas.Count == 0) return;

            NameplateManager mgr = FindManager();
            if (mgr == null) { ExtLog.Warn("GeoRegionNameplates: 找不到 NameplateManager"); return; }

            if (_fiPrefab == null || _miNewNameplate == null || _miSetText == null)
            {
                ExtLog.Warn("GeoRegionNameplates: 反射成员缺失，跳过大区名牌");
                return;
            }

            NameplateText prefab = null;
            try { prefab = _fiPrefab.GetValue(mgr) as NameplateText; } catch { }
            if (prefab == null) { ExtLog.Warn("GeoRegionNameplates: manager.prefab 为 null"); return; }

            _visible = true;
            int ok = 0;

            foreach (GeoRegion.Area a in pAreas)
            {
                if (a == null || a.isFragment) continue;
                if (string.IsNullOrEmpty(a.name)) continue;

                try
                {
                    NameplateText nt = UnityEngine.Object.Instantiate(prefab, mgr.transform);
                    if (nt == null) continue;

                    nt.gameObject.name = "Ext1_RegionName_" + a.name;

                    // 注册到 manager
                    _miNewNameplate.Invoke(nt, new object[] { mgr, "ext1 region " + a.id });

                    // ★ 只保留名字：关掉所有图标/徽章
                    HideAllIcons(nt);

                    // 设置文字与世界坐标
                    Vector3 pos = AnchorOf(a);
                    _miSetText.Invoke(nt, new object[] { a.name, pos, 0 });

                    try { nt.gameObject.SetActive(true); } catch { }

                    _own.Add(nt);
                    _ownArea.Add(a);
                    ok++;
                }
                catch (Exception e)
                {
                    ExtLog.Debug("GeoRegionNameplates: 创建名牌失败 " + e.Message);
                }
            }

            ExtLog.Info($"GeoRegionNameplates: 创建 {ok} 个大区名牌（复用游戏预制体）");
        }

        /// <summary>大区质心的地图世界坐标（名牌固定挂在这个点上）。</summary>
        private static Vector3 AnchorOf(GeoRegion.Area pArea)
        {
            return new Vector3(pArea.centroidX + 0.5f, pArea.centroidY + 0.5f, 0f);
        }

        /// <summary>
        /// 2026-12-24：原版 NameplateText.setText 只转换一次世界坐标，之后不会自行跟随相机。
        /// 重复调用 setText（同文案）→ updatePositionAndRect → camera.WorldToScreenPoint，
        /// 让平移/缩放后的名牌重新贴回大区质心；文字与宽度缓存不变，不重建对象。
        /// </summary>
        private static void RefreshPositions()
        {
            if (_miSetText == null) return;
            for (int i = 0; i < _own.Count; i++)
            {
                NameplateText nt = _own[i];
                GeoRegion.Area a = _ownArea[i];
                if (nt == null || a == null) continue;
                try { _miSetText.Invoke(nt, new object[] { a.name ?? string.Empty, AnchorOf(a), 0 }); }
                catch { }
            }
        }

        // ═══════════ 隐藏 ═══════════

        public static void Hide()
        {
            HideInternal();
            _visible = false;
        }

        private static void HideInternal()
        {
            foreach (NameplateText nt in _own)
            {
                try { if (nt != null && nt.gameObject != null) UnityEngine.Object.Destroy(nt.gameObject); }
                catch { }
            }
            _own.Clear();
            _ownArea.Clear();

            foreach (NameplateText nt in _suppressed)
            {
                try
                {
                    if (nt != null && nt.gameObject != null && !nt.gameObject.activeSelf)
                        nt.gameObject.SetActive(true);
                }
                catch { }
            }
            _suppressed.Clear();
        }

        // ═══════════ 强制隐藏图标（补丁） ═══════════

        /// <summary>
        /// 挂 checkActiveElements 的 postfix：每帧强制关掉所有图标。
        ///
        /// ═══ 为什么需要补丁 ═══
        /// 只在创建时设 _show_* = false 没用 —— 游戏每帧在 checkActiveElements()
        /// 里会根据 nova_object 的实际状态重新写这些开关（我们的名牌 nano_object
        /// 是空的，游戏可能因此用了默认值，导致图标全部显现）。
        ///
        /// 所以在游戏算完之后再覆盖一次。
        /// ═══
        /// </summary>
        private static void AfterCheckActiveElements(NameplateText __instance)
        {
            if (!_visible || __instance == null) return;
            if (!_own.Contains(__instance)) return;   // 只处理自己创建的

            SetAllShowFlagsFalse(__instance);
        }

        /// <summary>安装补丁。</summary>
        public static void Install(Harmony pHarmony)
        {
            try
            {
                MethodInfo target = AccessTools.Method(typeof(NameplateText), "checkActiveElements");
                if (target == null)
                {
                    ExtLog.Warn("GeoRegionNameplates: 找不到 checkActiveElements");
                    return;
                }

                pHarmony.Patch(target,
                    postfix: new HarmonyMethod(typeof(GeoRegionNameplates), nameof(AfterCheckActiveElements)));

                ExtLog.Info("GeoRegionNameplates: 已挂 checkActiveElements（强制隐藏图标）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("GeoRegionNameplates.Install 失败: " + e.Message);
            }
        }
        public static void Clear()
        {
            Hide();
        }

        // ═══════════ 隐藏所有图标 ═══════════

        /// <summary>
        /// 关掉名牌上的所有图标与徽章，只留下名字。
        ///
        /// ═══ 为什么要这么做 ═══
        /// NameplateText 预制体自带一整套徽章：种族、宗教、文化、语言、
        /// 王国、联盟、氏族、家族、军队、城市…外加一个背景图。
        /// 我们是「大区」名牌，这些属性都不适用，显示出来只是一堆无意义图标。
        ///
        /// 做法：
        ///   · 把所有 _show_* 布尔字段设为 false（游戏据此决定是否渲染）
        ///   · 直接把对应的 Image / Banner 组件 GameObject 关掉（双保险）
        /// ═══
        /// </summary>
        private static void HideAllIcons(NameplateText pNt)
        {
            if (pNt == null) return;
            SetAllShowFlagsFalse(pNt);
            DestroyIconObjects(pNt);
        }

        /// <summary>
        /// 兜底方案：物理销毁名牌上除文字外的所有子对象。
        ///
        /// ═══ 为什么必须这么做 ═══
        /// 只改 _show_* 开关无效 —— 游戏每帧在 checkActiveElements() 里重算，
        /// 我们的名牌没有绑定 nano_object，游戏拿不到有效状态，把图标全显示了。
        ///
        /// 直接销毁 GameObject，游戏就再也没有东西可显示。
        ///
        /// ═══ 如何保证不误删文字 ═══
        /// 1. 收集「文字节点」及其所有祖先（这条链必须保留）
        /// 2. 收集「图标节点」（_icon_* / _banner_* / _conquer_* 等）
        /// 3. 只销毁图标节点中、且不在保留链上的那些
        /// ═══
        /// </summary>
        private static void DestroyIconObjects(NameplateText pNt)
        {
            if (pNt == null || pNt.gameObject == null) return;

            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            // ── ① 找到文字节点 ──
            Transform textTr = null;
            try
            {
                FieldInfo tf = typeof(NameplateText).GetField("_text_name", F);
                var text = tf != null ? tf.GetValue(pNt) as Component : null;
                if (text != null) textTr = text.transform;
            }
            catch { }

            if (textTr == null)
            {
                ExtLog.Warn("GeoRegionNameplates: 找不到 _text_name，跳过滤图标");
                return;
            }

            // ── ② 计算必须保留的层级链（文字 → 名牌根）──
            var keep = new HashSet<Transform>();
            {
                Transform t = textTr;
                while (t != null)
                {
                    keep.Add(t);
                    if (t == pNt.transform) break;
                    t = t.parent;
                }
            }

            // ── ③ 从名牌根向下遍历，销毁所有不在保留链上的节点 ──
            //
            // 不依赖任何字段名 —— 只要不是文字的祖先/自身，全部销毁。
            // 这样无论图标挂在哪个字段、叫什么名字，都逃不掉。
            int destroyed = 0;
            var victims = new List<Transform>();

            CollectVictims(pNt.transform, keep, textTr, victims);

            foreach (Transform tr in victims)
            {
                try
                {
                    if (tr == null) continue;
                    UnityEngine.Object.Destroy(tr.gameObject);
                    destroyed++;
                }
                catch { }
            }

            if (_destroyLogCount++ < 3)
            {
                ExtLog.Info($"GeoRegionNameplates: 销毁图标节点 {destroyed} 个，保留文字链 {keep.Count} 层");
            }
        }

        /// <summary>
        /// 递归收集「不在保留链上」的子节点作为销毁目标。
        ///
        /// 规则：
        ///   · 若某节点是保留链的一环 → 递归进去继续找
        ///   · 若某节点不是 → 整个子树销毁（加入 victims，不再深入）
        /// </summary>
        private static void CollectVictims(Transform pNode, HashSet<Transform> pKeep,
                                            Transform pTextTr, List<Transform> pVictims)
        {
            if (pNode == null) return;

            int n = pNode.childCount;
            for (int i = 0; i < n; i++)
            {
                Transform child = pNode.GetChild(i);
                if (child == null) continue;

                if (pKeep.Contains(child))
                {
                    // 保留链的一环 → 继续向下
                    CollectVictims(child, pKeep, pTextTr, pVictims);
                }
                else
                {
                    // 不在保留链 → 整棵子树销毁
                    pVictims.Add(child);
                }
            }
        }


        private static int _destroyLogCount;        /// <summary>诊断：打印名牌的完整子对象树。</summary>
        private static void DumpHierarchy(NameplateText pNt)
        {
            if (pNt == null) return;
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("名牌层级: ");
                DumpNode(pNt.transform, 0, sb, 40);
                ExtLog.Info("GeoRegionNameplates " + sb);
            }
            catch { }
        }

        private static void DumpNode(Transform pT, int pDepth, System.Text.StringBuilder pSb, int pBudget)
        {
            if (pT == null || pDepth > 4 || pSb.Length > 1800) return;

            pSb.Append("\n").Append(new string(' ', pDepth * 2)).Append(pT.name);
            if (!pT.gameObject.activeSelf) pSb.Append("(off)");

            int n = pT.childCount;
            for (int i = 0; i < n && i < 12; i++)
            {
                if (pSb.Length > 1800) return;
                DumpNode(pT.GetChild(i), pDepth + 1, pSb, pBudget);
            }
        }


        /// <summary>把所有 _show_* 开关设为 false。</summary>
        private static void SetAllShowFlagsFalse(NameplateText pNt)
        {
            if (pNt == null) return;
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            try
            {
                foreach (FieldInfo f in typeof(NameplateText).GetFields(F))
                {
                    if (f.FieldType != typeof(bool)) continue;
                    if (!f.Name.StartsWith("_show_", StringComparison.Ordinal)) continue;
                    try { f.SetValue(pNt, false); } catch { }
                }
            }
            catch { }
        }

        // ═══════════ 每帧维护 ═══════════

        public static void Tick()
        {
            if (!_visible) return;

            // 视窗平移/缩放后把名牌重新投影到屏幕；必须每帧做（相机由游戏持续改动）。
            RefreshPositions();

            NameplateManager mgr = FindManager();
            if (mgr == null || _fiActive == null) return;

            try
            {
                var list = _fiActive.GetValue(mgr) as System.Collections.IList;
                if (list == null) return;

                for (int i = 0; i < list.Count; i++)
                {
                    var nt = list[i] as NameplateText;
                    if (nt == null) continue;
                    if (_own.Contains(nt)) continue;   // 自己的不动

                    try
                    {
                        if (nt.gameObject != null && nt.gameObject.activeSelf)
                        {
                            nt.gameObject.SetActive(false);
                            if (!_suppressed.Contains(nt)) _suppressed.Add(nt);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
    }
}
