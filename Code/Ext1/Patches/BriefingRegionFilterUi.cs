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
    /// 需求6（UI）：史官简报的「大区筛选栏」。
    ///
    /// ═══ 设计要点 ═══
    ///
    /// 1. 不扩张窗口：本体的 `ApplyLayoutGeometry` 有 IL 编译问题（Harmony 无法挂载），
    ///    想改窗口高度就必须改这个方法，风险太高。改成**不扩张**，直接占用原底部条的左侧。
    ///
    /// 2. 筛选栏放在原底部条「透明」标签的位置，把滑条整体右移。
    ///    这样不新增任何高度，也不挡任何原有内容。
    ///
    ///    改造前： [透明] [══════ 滑条 ══════] 72%
    ///    改造后： [大区▼][透明][══ 滑条 ══] 72%
    ///
    /// 3. 用每帧 `LateUpdate` 自行同步位置，不挂载本体的布局方法。
    ///
    /// 4. 弹窗限制高度 + 可滚动，绝不铺满整窗。
    /// ═══
    /// </summary>
    internal static class BriefingRegionFilterUi
    {
        private static bool _patched;

        private static GameObject _barGo;
        private static RectTransform _barRect;
        private static Text _valueLabel;
        private static Image _valueBg;

        private static Transform _footerRef;
        private static RectTransform _footerRect;
        private static Canvas _canvas;

        private static bool _created;
        private static float _lastW, _lastH;

        /// <summary>
        /// footer 子对象的「原始位置」基准。
        /// 让 PushFooterContentRight 幂等——重复调用只按基准+固定偏移摆放，不会累积漂移。
        /// 每次窗口重建时清空，重新采集。
        /// </summary>
        private static readonly Dictionary<Transform, Vector2> _origPos = new Dictionary<Transform, Vector2>();
        private static readonly Dictionary<Transform, Vector2> _origMin = new Dictionary<Transform, Vector2>();
        /// <summary>按基准采集的原始尺寸（滑条缩窄用）。</summary>
        private static readonly Dictionary<Transform, Vector2> _origSize = new Dictionary<Transform, Vector2>();

        /// <summary>窗口实例（用于反射调用 UpdateSliderVisuals）。</summary>
        private static object _windowRef;

        // 尺寸常量
        private const float BAR_W_BASE = 62f;      // 选择按钮宽度（未乘 scale）
        private const float BAR_H_BASE = 18f;
        private const float POPUP_MAX_H = 220f;    // 弹窗最大高度

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            Type win = ZfzBridge.FindType("Chinese_Name.ui.WorldBriefingWindow");
            if (win == null)
            {
                ExtLog.Warn("BriefingFilterUi: 未找到 WorldBriefingWindow");
                return;
            }

            // 只挂 Build（ApplyLayoutGeometry 的 IL 有问题，挂不上）
            try
            {
                MethodInfo m = ZfzBridge.FindMethod(win, "Build", 0);
                if (m != null)
                {
                    pHarmony.Patch(m,
                        postfix: new HarmonyMethod(typeof(BriefingRegionFilterUi), nameof(AfterBuild)));
                    ExtLog.Info("BriefingFilterUi: 已挂 Build");
                }
            }
            catch (Exception e) { ExtLog.Warn("BriefingFilterUi: Build 挂载失败 " + e.Message); }

            _patched = true;
        }

        // ═══════════ 创建 ═══════════

        private static void AfterBuild(object __instance)
        {
            try
            {
                if (__instance == null) return;

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                Type t = __instance.GetType();

                FieldInfo fiFooter = t.GetField("_footer", F);
                if (fiFooter == null) { ExtLog.Warn("BriefingFilterUi: 找不到 _footer"); return; }

                Transform footer = fiFooter.GetValue(__instance) as Transform;
                if (footer == null) { ExtLog.Warn("BriefingFilterUi: _footer 为 null"); return; }

                _footerRef = footer;
                _footerRect = footer as RectTransform;

                if (_barGo != null) { try { UnityEngine.Object.Destroy(_barGo); } catch { } }

                // ★ 必须清掉尺寸缓存。
                //
                // SyncLayout 用 _lastW/_lastH（static）做「尺寸没变就跳过」的优化。
                // 关掉窗口再打开时，新 footer 的宽高和上次一样 → 缓存判定为「没变」
                // → 直接 return，新建的按钮永远拿不到 sizeDelta，
                //   保持 RectTransform 默认的 100×100 → 看起来变大了一圈。
                _lastW = -1f;
                _lastH = -1f;
                _origPos.Clear();
                _origMin.Clear();
                _origSize.Clear();
                _windowRef = __instance;

                CreateBar(footer, __instance);
                _created = true;

                // 挂一个驱动器：每帧同步位置 + 移动滑条
                var driver = footer.gameObject.GetComponent<FilterLayoutDriver>();
                if (driver == null) driver = footer.gameObject.AddComponent<FilterLayoutDriver>();

                ExtLog.Info("BriefingFilterUi: 已创建大区筛选按钮（占用底部条左端）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("BriefingFilterUi.AfterBuild: " + e.Message);
            }
        }

        private static void CreateBar(Transform pFooter, object pWindow)
        {
            var go = new GameObject("ext1_briefing_region_btn",
                typeof(RectTransform), typeof(Image), typeof(Button));
            go.transform.SetParent(pFooter, false);

            _barGo = go;
            _barRect = go.transform as RectTransform;

            _valueBg = go.GetComponent<Image>();
            _valueBg.color = new Color(0.28f, 0.27f, 0.24f, 1f);
            _valueBg.raycastTarget = true;

            var btn = go.GetComponent<Button>();
            btn.targetGraphic = _valueBg;
            btn.transition = Selectable.Transition.ColorTint;
            btn.onClick.AddListener(ShowPopup);

            // 文字（左对齐，右边留箭头）
            var txtGo = new GameObject("label", typeof(RectTransform));
            txtGo.transform.SetParent(go.transform, false);
            var tr = txtGo.transform as RectTransform;
            tr.anchorMin = Vector2.zero;
            tr.anchorMax = Vector2.one;
            tr.offsetMin = new Vector2(4f, 0f);
            tr.offsetMax = new Vector2(-11f, 0f);

            _valueLabel = txtGo.AddComponent<Text>();
            _valueLabel.text = "全部";
            _valueLabel.alignment = TextAnchor.MiddleLeft;
            _valueLabel.fontSize = 10;
            _valueLabel.color = new Color(0.93f, 0.91f, 0.85f, 1f);
            _valueLabel.raycastTarget = false;
            _valueLabel.horizontalOverflow = HorizontalWrapMode.Wrap;
            _valueLabel.verticalOverflow = VerticalWrapMode.Truncate;

            // 箭头
            var arrowGo = new GameObject("arrow", typeof(RectTransform));
            arrowGo.transform.SetParent(go.transform, false);
            var ar = arrowGo.transform as RectTransform;
            ar.anchorMin = new Vector2(1f, 0f);
            ar.anchorMax = new Vector2(1f, 1f);
            ar.pivot = new Vector2(1f, 0.5f);
            ar.anchoredPosition = new Vector2(-2f, 0f);
            ar.sizeDelta = new Vector2(9f, 0f);

            var arrow = arrowGo.AddComponent<Text>();
            arrow.text = "▼";
            arrow.alignment = TextAnchor.MiddleCenter;
            arrow.fontSize = 7;
            arrow.color = new Color(0.68f, 0.66f, 0.60f, 1f);
            arrow.raycastTarget = false;

            Font f = GetFont(pWindow);
            if (f != null)
            {
                try { _valueLabel.font = f; } catch { }
                try { arrow.font = f; } catch { }
            }

            BriefingRegionFilter.ButtonLabel = _valueLabel;
        }

        // ═══════════ 每帧同步 ═══════════

        internal static void SyncLayout()
        {
            try
            {
                if (!_created || _barRect == null || _footerRect == null) return;

                float fw = _footerRect.rect.width;
                float fh = _footerRect.rect.height;
                if (fw <= 0f || fh <= 0f) return;

                // 只在尺寸变化时调整（省开销）
                if (Mathf.Abs(fw - _lastW) < 0.5f && Mathf.Abs(fh - _lastH) < 0.5f) return;
                _lastW = fw;
                _lastH = fh;

                // 布局刚重置过所有 rect，基准要重新采集
                _origPos.Clear();
                _origMin.Clear();
                _origSize.Clear();

                float scale = Mathf.Clamp(fh / 20f, 0.7f, 2.0f);

                float barW = Mathf.Min(BAR_W_BASE * scale, fw * 0.45f);
                float barH = Mathf.Max(12f, fh - 4f * scale);

                // 放在 footer 左端
                _barRect.anchorMin = new Vector2(0f, 0.5f);
                _barRect.anchorMax = new Vector2(0f, 0.5f);
                _barRect.pivot = new Vector2(0f, 0.5f);
                _barRect.anchoredPosition = new Vector2(3f, 0f);
                _barRect.sizeDelta = new Vector2(barW, barH);

                int fs = Mathf.Clamp(Mathf.RoundToInt(barH * 0.56f), 7, 13);
                if (_valueLabel != null) _valueLabel.fontSize = fs;

                // ★ 把原底部条的「透明」标签和滑条整体右移，让出空间
                PushFooterContentRight(barW + 8f);
            }
            catch (Exception e)
            {
                ExtLog.Debug("BriefingFilterUi.SyncLayout: " + e.Message);
            }
        }

        /// <summary>
        /// 把 footer 里原有的子对象（除我们自己的）整体右移。
        ///
        /// 本体 footer 的子对象：
        ///   _opacityLabel  (「透明」)
        ///   _opacityValueText (「72%」)
        ///   _sliderTrackRect (滑条容器)
        ///   topRule (分隔线，不动)
        /// </summary>
        /// <summary>
        /// 为左上角的大区筛选按钮腾出空间。
        ///
        /// ═══ 做法 ═══
        ///
        /// footer 里三个元素（本体 LayoutFooterControls 摆放）：
        ///   · 「透明」标签（左对齐）        → 右移
        ///   · 滑条容器（含底轨/填充/滑柄）  → 右移 + 同比缩窄
        ///   · 「72%」数值（右对齐）        → 不动（贴着右边界）
        ///
        /// 只移不缩的话，滑条右端会顶出面板边框，所以移动多少就缩短多少。
        /// 基准值按「本次布局后的原始位置/尺寸」采集，重复调用幂等。
        /// ═══
        /// </summary>
        private static void PushFooterContentRight(float pInset)
        {
            try
            {
                if (_footerRef == null || pInset <= 0f) return;

                foreach (Transform child in _footerRef)
                {
                    if (child == null) continue;
                    if (child.gameObject == _barGo) continue;   // 自己的按钮不动

                    var rt = child as RectTransform;
                    if (rt == null) continue;

                    // 顶部分隔线：高 1px，铺满整宽，不动
                    if (Mathf.Abs(rt.rect.height) <= 1.5f) continue;

                    string n = child.name;

                    if (n == "cn_briefing_opacity_slider")
                    {
                        // 滑条：右移 + 缩窄
                        Vector2 op, os;
                        if (!_origPos.TryGetValue(child, out op))
                        {
                            op = rt.anchoredPosition;
                            _origPos[child] = op;
                        }
                        if (!_origSize.TryGetValue(child, out os))
                        {
                            os = rt.sizeDelta;
                            _origSize[child] = os;
                        }

                        rt.anchoredPosition = new Vector2(op.x + pInset, op.y);
                        rt.sizeDelta = new Vector2(Mathf.Max(24f, os.x - pInset), os.y);

                        // 滑条底轨是它的子对象，宽度要跟着缩
                        Transform bg = child.Find("cn_opacity_track_bg");
                        if (bg != null)
                        {
                            var brt = bg as RectTransform;
                            if (brt != null)
                            {
                                Vector2 bpos, bsize;
                                if (!_origPos.TryGetValue(bg, out bpos))
                                {
                                    bpos = brt.anchoredPosition;
                                    _origPos[bg] = bpos;
                                }
                                if (!_origSize.TryGetValue(bg, out bsize))
                                {
                                    bsize = brt.sizeDelta;
                                    _origSize[bg] = bsize;
                                }
                                brt.sizeDelta = new Vector2(Mathf.Max(24f, bsize.x - pInset), bsize.y);
                            }
                        }
                        continue;
                    }

                    // 右对齐的数值文本：贴着右边界，不能动
                    var txt = child.GetComponent<Text>();
                    if (txt != null && txt.alignment == TextAnchor.MiddleRight) continue;

                    Vector2 opos;
                    if (!_origPos.TryGetValue(child, out opos))
                    {
                        opos = rt.anchoredPosition;
                        _origPos[child] = opos;
                    }
                    rt.anchoredPosition = new Vector2(opos.x + pInset, opos.y);
                }

                // 让滑条内部的填充条与滑柄按新宽度重算
                InvokeUpdateSliderVisuals();
            }
            catch (Exception e)
            {
                ExtLog.Debug("BriefingFilterUi.PushFooterContentRight: " + e.Message);
            }
        }

        /// <summary>调用本体的 UpdateSliderVisuals()（无参重载），让填充/滑柄跟随新宽度。</summary>
        private static void InvokeUpdateSliderVisuals()
        {
            try
            {
                if (_windowRef == null) return;

                MethodInfo m = _windowRef.GetType().GetMethod("UpdateSliderVisuals",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);

                if (m != null) m.Invoke(_windowRef, null);
            }
            catch { }
        }

        // ═══════════ 弹窗 ═══════════

        private static void ShowPopup()
        {
            try
            {
                if (BriefingRegionFilter.PopupRoot != null)
                {
                    UnityEngine.Object.Destroy(BriefingRegionFilter.PopupRoot);
                    BriefingRegionFilter.PopupRoot = null;
                    return;
                }

                List<GeoRegion.Area> choices = BriefingRegionFilter.BuildChoices();
                if (choices.Count == 0)
                {
                    ExtLog.Warn("BriefingFilterUi: 没有可选大区");
                    return;
                }

                BuildPopup(choices);
            }
            catch (Exception e)
            {
                ExtLog.Warn("BriefingFilterUi.ShowPopup: " + e.Message);
            }
        }

        private static void BuildPopup(List<GeoRegion.Area> pChoices)
        {
            if (_barRect == null) return;

            // ★ 挂到 Canvas 根，而不是窗口内部：
            //   挂在窗口里会被 VerticalLayoutGroup/ContentSizeFitter 拉伸，
            //   结果铺满整个窗口挡住内容。
            Transform host = GetCanvasTransform();
            if (host == null) host = _barRect.root;

            var root = new GameObject("ext1_region_popup",
                typeof(RectTransform), typeof(Image), typeof(ScrollRect));
            root.transform.SetParent(host, false);

            var rt = root.transform as RectTransform;

            float rowH = 20f;
            int rows = pChoices.Count + 1;
            float contentH = rowH * rows + 8f;
            float viewH = Mathf.Min(contentH, POPUP_MAX_H);
            float w = 170f;

            rt.anchorMin = new Vector2(0f, 0f);
            rt.anchorMax = new Vector2(0f, 0f);
            rt.pivot = new Vector2(0f, 0f);
            rt.sizeDelta = new Vector2(w, viewH);

            var bg = root.GetComponent<Image>();
            bg.color = new Color(0.10f, 0.095f, 0.088f, 0.98f);
            bg.raycastTarget = true;

            // 内容容器（可滚动）
            var contentGo = new GameObject("content", typeof(RectTransform), typeof(VerticalLayoutGroup),
                typeof(ContentSizeFitter));
            contentGo.transform.SetParent(root.transform, false);
            var contentRt = contentGo.transform as RectTransform;
            contentRt.anchorMin = new Vector2(0f, 1f);
            contentRt.anchorMax = new Vector2(1f, 1f);
            contentRt.pivot = new Vector2(0f, 1f);
            contentRt.anchoredPosition = Vector2.zero;
            contentRt.sizeDelta = new Vector2(0f, contentH);

            var vlg = contentGo.GetComponent<VerticalLayoutGroup>();
            vlg.spacing = 1f;
            vlg.padding = new RectOffset(3, 3, 3, 3);
            vlg.childForceExpandHeight = false;
            vlg.childForceExpandWidth = true;
            vlg.childControlHeight = true;
            vlg.childControlWidth = true;

            var fitter = contentGo.GetComponent<ContentSizeFitter>();
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            AddRow(contentGo.transform, "全部", null, rowH);
            foreach (GeoRegion.Area a in pChoices)
                AddRow(contentGo.transform, a.name, a, rowH);

            var scroll = root.GetComponent<ScrollRect>();
            scroll.content = contentRt;
            scroll.viewport = rt;
            scroll.horizontal = false;
            scroll.vertical = true;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 12f;

            // ★ 定位到按钮正下方（贴住按钮底边）
            //
            // 做法：用世界坐标算出色块位置，再转成 host 的局部坐标。
            // 这样不管 host 是什么 Canvas/锚点，都能对齐。
            try
            {
                RectTransform hostRt = rt.parent as RectTransform;
                if (hostRt != null)
                {
                    // 按钮底边中心的世界坐标
                    Vector3 btnWorld = _barRect.position;
                    float halfH = _barRect.rect.height * 0.5f;
                    Vector3 bottomWorld = new Vector3(btnWorld.x - _barRect.rect.width * 0.5f,
                                                      btnWorld.y - halfH - 2f,
                                                      btnWorld.z);

                    Camera cam = GetCanvasCamera();
                    Vector3 screenPt = RectTransformUtility.WorldToScreenPoint(cam, bottomWorld);

                    Vector2 localPt;
                    if (RectTransformUtility.ScreenPointToLocalPointInRectangle(
                        hostRt, screenPt, cam, out localPt))
                    {
                        // ScreenPointToLocalPointInRectangle 返回的是「相对 host 中心」的坐标
                        // 加回 host 中心偏移，得到相对 pivot 的坐标
                        Vector2 hostCenter = new Vector2(
                            (0.5f - hostRt.pivot.x) * hostRt.rect.width,
                            (0.5f - hostRt.pivot.y) * hostRt.rect.height);

                        rt.anchorMin = hostRt.pivot;
                        rt.anchorMax = hostRt.pivot;
                        rt.pivot = new Vector2(0f, 1f);      // 以左上为锚点，向下伸展

                        rt.anchoredPosition = localPt + hostCenter;
                    }
                }
            }
            catch (Exception pe)
            {
                ExtLog.Debug("BriefingFilterUi: 弹窗定位失败 " + pe.Message);
            }
            BriefingRegionFilter.PopupRoot = root;

            ExtLog.Info($"BriefingFilterUi: 弹出大区列表 {rows} 项（高 {viewH:F0}px）");
        }

        private static Camera GetCanvasCamera()
        {
            try
            {
                if (_canvas != null && _canvas.renderMode == RenderMode.ScreenSpaceCamera)
                    return _canvas.worldCamera;
            }
            catch { }
            return null;
        }

        private static Transform GetCanvasTransform()
        {
            try
            {
                if (_footerRef == null) return null;

                // 向上找到 Canvas
                Transform t = _footerRef;
                while (t != null)
                {
                    var c = t.GetComponent<Canvas>();
                    if (c != null) { _canvas = c; return t; }
                    t = t.parent;
                }
            }
            catch { }
            return null;
        }

        private static void AddRow(Transform pParent, string pText, GeoRegion.Area pArea, float pRowH)
        {
            var row = new GameObject("row", typeof(RectTransform), typeof(Image), typeof(Button));
            row.transform.SetParent(pParent, false);

            var img = row.GetComponent<Image>();
            bool selected = (pArea == null && !BriefingRegionFilter.HasFilter)
                         || (pArea != null && BriefingRegionFilter.SelectedName == pArea.name);
            img.color = selected
                ? new Color(0.42f, 0.35f, 0.20f, 1f)
                : new Color(0.18f, 0.175f, 0.16f, 1f);

            var btn = row.GetComponent<Button>();
            btn.targetGraphic = img;
            btn.transition = Selectable.Transition.ColorTint;
            btn.onClick.AddListener(delegate
            {
                BriefingRegionFilter.Select(pArea);
                if (BriefingRegionFilter.PopupRoot != null)
                {
                    UnityEngine.Object.Destroy(BriefingRegionFilter.PopupRoot);
                    BriefingRegionFilter.PopupRoot = null;
                }
            });

            var labelGo = new GameObject("label", typeof(RectTransform));
            labelGo.transform.SetParent(row.transform, false);
            var lr = labelGo.transform as RectTransform;
            lr.anchorMin = Vector2.zero;
            lr.anchorMax = Vector2.one;
            lr.offsetMin = new Vector2(7f, 0f);
            lr.offsetMax = new Vector2(-7f, 0f);

            var txt = labelGo.AddComponent<Text>();
            txt.text = pArea != null ? pText + "   " + FormatLand(pArea.land) : pText;
            txt.alignment = TextAnchor.MiddleLeft;
            txt.fontSize = 11;
            txt.color = new Color(0.90f, 0.88f, 0.82f, 1f);
            txt.raycastTarget = false;
            txt.horizontalOverflow = HorizontalWrapMode.Wrap;
            try { if (_valueLabel != null) txt.font = _valueLabel.font; } catch { }

            var le = row.AddComponent<LayoutElement>();
            le.minHeight = pRowH;
            le.preferredHeight = pRowH;
        }

        private static string FormatLand(int pLand)
        {
            if (pLand >= 10000) return (pLand / 10000f).ToString("F1") + "万";
            return pLand.ToString();
        }

        // ═══════════ 字体 ═══════════

        private static Font GetFont(object pWindow)
        {
            try
            {
                if (pWindow != null)
                {
                    const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    Type t = pWindow.GetType();

                    foreach (string fn in new[] { "_opacityLabel", "_opacityValueText", "_headerTitle" })
                    {
                        FieldInfo f = t.GetField(fn, F);
                        if (f == null) continue;
                        var txt = f.GetValue(pWindow) as Text;
                        if (txt != null && txt.font != null) return txt.font;
                    }
                }
            }
            catch { }

            try
            {
                var f = Font.CreateDynamicFontFromOSFont(
                    new string[] { "Microsoft YaHei", "SimHei", "SimSun" }, 12);
                if (f != null) return f;
            }
            catch { }

            return Resources.GetBuiltinResource<Font>("Arial.ttf");
        }
    }

    /// <summary>
    /// 布局驱动器：每帧同步筛选按钮位置。
    /// 不用挂载本体的 ApplyLayoutGeometry（它的 IL 编译失败）。
    /// </summary>
    internal sealed class FilterLayoutDriver : MonoBehaviour
    {
        private void LateUpdate()
        {
            try
            {
                BriefingRegionFilterUi.SyncLayout();
            }
            catch { }
        }
    }
}
