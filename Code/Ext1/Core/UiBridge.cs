using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;

namespace ZongFaZhiExt.Core
{
    /// <summary>
    /// 宗法制 UI 工具集的反射封装（需求② 复现本体界面风格）。
    ///
    /// 背景：Chinese_Name.ui.kit 下的 UiWindow / UiKit / UiPalette / UiFontRole
    /// 全部是 internal，扩展模块 是独立程序集，无法编译期引用。
    /// 但它们的静态方法可以通过反射调用，足以拼出一模一样的界面。
    ///
    /// 设计原则：
    ///   - 所有成员查找结果缓存，避免每帧反射
    ///   - 任何一步失败都不抛异常，只是该项不可用（返回 null / 默认值）
    ///   - 找不到本体时 IsAvailable 为 false，调用方自行降级
    /// </summary>
    internal static class UiBridge
    {
        private const string KitNs = "Chinese_Name.ui.kit.";

        private static bool _init;
        private static bool _available;

        // 类型
        private static Type _uiWindow, _uiKit, _uiPalette, _uiFontRole;

        // UiWindow 静态方法
        private static MethodInfo _openReader5;   // (Transform, string, float, float, UnityAction)
        private static MethodInfo _openReader3;   // (Transform, string, UnityAction)

        // UiWindow 实例属性
        private static PropertyInfo _propContent, _propDesignScale, _propContentWidth, _propContentHeight;

        // UiKit 静态方法
        private static MethodInfo _plate, _textAt, _label, _hairline, _clear, _applyFont;

        // UiPalette 静态字段
        private static PropertyInfo _colText, _colMuted, _colGold, _colLine, _colRow, _colRowAlt, _colRowFaint;
        private static PropertyInfo _colReaderText, _colReaderMuted, _colReaderGold;
        private static PropertyInfo _colSlabAlive, _colSlabGold, _colSlabInk, _colSlabInkMuted;
        private static PropertyInfo _colSlabRowOdd, _colSlabRowEven, _colSlabRowHover;
        private static PropertyInfo _colMartialInk, _colCivilInk, _colSealInk, _colBronzeHi;

        // UiFontRole 枚举值
        private static object _roleBody, _roleTitle;

        public static bool IsAvailable { get { EnsureInit(); return _available; } }

        private static void EnsureInit()
        {
            if (_init) return;
            _init = true;

            try
            {
                _uiWindow = ZfzBridge.FindType(KitNs + "UiWindow");
                _uiKit = ZfzBridge.FindType(KitNs + "UiKit");
                _uiPalette = ZfzBridge.FindType(KitNs + "UiPalette");
                _uiFontRole = ZfzBridge.FindType(KitNs + "UiFontRole");

                if (_uiWindow == null || _uiKit == null)
                {
                    ExtLog.Warn("UiBridge: 未找到 UriWindow/UiKit，界面功能不可用");
                    return;
                }

                const BindingFlags sf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                const BindingFlags inf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                // ---- UiWindow.OpenReader ----
                foreach (MethodInfo m in _uiWindow.GetMethods(sf))
                {
                    if (m.Name != "OpenReader") continue;
                    int n = m.GetParameters().Length;
                    if (n == 5) _openReader5 = m;
                    else if (n == 3) _openReader3 = m;
                }

                // ---- UiWindow.Content / DesignScale ----
                _propContent = _uiWindow.GetProperty("Content", inf);
                _propDesignScale = _uiWindow.GetProperty("DesignScale", inf);
                _propContentWidth = _uiWindow.GetProperty("ContentWidth", inf);
                _propContentHeight = _uiWindow.GetProperty("ContentHeight", inf);

                // ---- UiKit ----
                if (_uiKit != null)
                {
                    foreach (MethodInfo m in _uiKit.GetMethods(sf))
                    {
                        switch (m.Name)
                        {
                            case "Plate": if (m.GetParameters().Length == 10) _plate = m; break;
                            case "TextAt": if (m.GetParameters().Length == 10) _textAt = m; break;
                            case "Label": if (m.GetParameters().Length == 8) _label = m; break;
                            case "Hairline": if (m.GetParameters().Length == 5) _hairline = m; break;
                            case "Clear": if (m.GetParameters().Length == 1) _clear = m; break;
                            case "ApplyFont": if (m.GetParameters().Length == 1) _applyFont = m; break;
                        }
                    }
                }

                // ---- UiPalette ----
                if (_uiPalette != null)
                {
                    _colText = FindColor("Text");
                    _colMuted = FindColor("Muted");
                    _colGold = FindColor("Gold");
                    _colLine = FindColor("Line");
                    _colRow = FindColor("Row");
                    _colRowAlt = FindColor("RowAlt");
                    _colRowFaint = FindColor("RowFaint");

                    // 阅读器宽窗专用（在灰底上对比更强）
                    _colReaderText = FindColor("ReaderText");
                    _colReaderMuted = FindColor("ReaderMuted");
                    _colReaderGold = FindColor("ReaderGold");

                    // 石板书页专用
                    _colSlabInk = FindColor("SlabInk");
                    _colSlabInkMuted = FindColor("SlabInkMuted");
                    _colSlabGold = FindColor("SlabGold");
                    _colSlabAlive = FindColor("SlabAlive");
                    _colSlabRowOdd = FindColor("SlabRowOdd");
                    _colSlabRowEven = FindColor("SlabRowEven");
                    _colSlabRowHover = FindColor("SlabRowHover");

                    _colMartialInk = FindColor("MartialInk");
                    _colCivilInk = FindColor("CivilInk");
                    _colSealInk = FindColor("SealInk");
                    _colBronzeHi = FindColor("BronzeHi");
                }

                // ---- UiFontRole ----
                if (_uiFontRole != null && _uiFontRole.IsEnum)
                {
                    try { _roleBody = Enum.Parse(_uiFontRole, "Body"); } catch { }
                    try { _roleTitle = Enum.Parse(_uiFontRole, "Title"); } catch { }
                }

                _available = _openReader3 != null || _openReader5 != null;
                if (_available)
                {
                    ExtLog.Info("UiBridge: 界面工具集就绪 " +
                                $"(OpenReader={(_openReader5 != null ? "5参数" : "3参数")}, " +
                                $"Plate={_plate != null}, TextAt={_textAt != null}, " +
                                $"Palette={_uiPalette != null})");
                }
                else
                {
                    ExtLog.Warn("UiBridge: UiWindow.OpenReader 不可用，界面功能关闭");
                }
            }
            catch (Exception e)
            {
                _available = false;
                ExtLog.Warn("UiBridge 初始化异常: " + e.Message);
            }
        }

        private static PropertyInfo FindColor(string pName)
        {
            try
            {
                const BindingFlags f = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                PropertyInfo p = _uiPalette.GetProperty(pName, f);
                if (p != null && p.PropertyType == typeof(Color)) return p;
                // 也可能是字段
                FieldInfo fi = _uiPalette.GetField(pName, f);
                if (fi != null && fi.FieldType == typeof(Color))
                {
                    // 用 getter 包一层不现实，直接返回 null，调用方用 GetColor 兜底
                    return null;
                }
            }
            catch
            {
            }
            return null;
        }

        // ---------------- 颜色 ----------------
        //
        // 选用原则：UI 底色偏灰，需要更强的对比。
        // 优先用本体"阅读器宽窗"专用色（Reader*），它比通用 Text/Muted 更亮。

        public static Color ColorText
        {
            get
            {
                // #E9E1CB 暖白，比通用 Text(#F5EDC6) 在灰底上更清晰
                return GetColor(_colReaderText,
                    GetColor(_colSlabInk,
                        GetColor(_colText, new Color(0.91f, 0.88f, 0.80f, 1f))));
            }
        }

        public static Color ColorMuted
        {
            get
            {
                // #BDB39A —— 不要太暗，灰底上要能读
                return GetColor(_colReaderMuted,
                    GetColor(_colSlabInkMuted,
                        GetColor(_colMuted, new Color(0.74f, 0.70f, 0.60f, 1f))));
            }
        }

        public static Color ColorGold
        {
            get
            {
                // #E2C07C 亮金
                return GetColor(_colReaderGold,
                    GetColor(_colSlabGold,
                        GetColor(_colGold, new Color(0.886f, 0.753f, 0.486f, 1f))));
            }
        }

        /// <summary>亮橙 —— 用于强调数字、帝王等最高优先级信息。</summary>
        public static Color ColorOrange
        {
            get
            {
                return GetColor(_colMartialInk, new Color(1f, 0.62f, 0.28f, 1f));
            }
        }

        /// <summary>在世/存活 —— 偏亮的黄绿色。</summary>
        public static Color ColorAlive
        {
            get
            {
                return GetColor(_colSlabAlive, new Color(0.80f, 0.90f, 0.58f, 1f));
            }
        }

        /// <summary>青色 —— 用于次要统计（太守等）。</summary>
        public static Color ColorCyan
        {
            get
            {
                return GetColor(_colCivilInk, new Color(0.55f, 0.82f, 0.80f, 1f));
            }
        }

        public static Color ColorLine { get { return GetColor(_colLine, new Color(1f, 1f, 1f, 0.28f)); } }
        public static Color ColorRow { get { return GetColor(_colRow, new Color(0f, 0f, 0f, 0.28f)); } }
        public static Color ColorRowAlt { get { return GetColor(_colRowAlt, new Color(0f, 0f, 0f, 0.12f)); } }

        private static Color GetColor(PropertyInfo pProp, Color pFallback)
        {
            EnsureInit();
            if (pProp == null) return pFallback;
            try
            {
                object v = pProp.GetValue(null, null);
                return v is Color c ? c : pFallback;
            }
            catch
            {
                return pFallback;
            }
        }

        // ---------------- 窗口 ----------------

        /// <summary>打开本体同款阅读器窗口。失败返回 null。</summary>
        public static object OpenReader(Transform pAnchor, string pTitle,
                                        float pWidth, float pHeight, Action pOnClose)
        {
            EnsureInit();
            if (!_available || pAnchor == null) return null;

            try
            {
                UnityEngine.Events.UnityAction cb = pOnClose == null
                    ? (UnityEngine.Events.UnityAction)null
                    : delegate { try { pOnClose(); } catch { } };

                if (_openReader5 != null)
                {
                    return _openReader5.Invoke(null, new object[] { pAnchor, pTitle, pWidth, pHeight, cb });
                }
                return _openReader3.Invoke(null, new object[] { pAnchor, pTitle, cb });
            }
            catch (Exception e)
            {
                ExtLog.Warn("UiBridge.OpenReader 失败: " + (e.InnerException ?? e).Message);
                return null;
            }
        }

        /// <summary>取窗口的内容容器（往里挂控件）。</summary>
        public static RectTransform Content(object pWindow)
        {
            EnsureInit();
            if (pWindow == null || _propContent == null) return null;
            try { return _propContent.GetValue(pWindow, null) as RectTransform; }
            catch { return null; }
        }

        public static float DesignScale(object pWindow)
        {
            EnsureInit();
            if (pWindow == null || _propDesignScale == null) return 1f;
            try { return Convert.ToSingle(_propDesignScale.GetValue(pWindow, null)); }
            catch { return 1f; }
        }

        // ---------------- 控件 ----------------

        /// <summary>按钮牌。失败返回 null。</summary>
        public static Button Plate(Transform pParent, string pName, string pText,
                                   float pX, float pY, float pW, float pH,
                                   Action pOnClick, Color pColor, float pFontSize)
        {
            EnsureInit();
            if (_plate == null || pParent == null) return null;
            try
            {
                UnityEngine.Events.UnityAction cb = pOnClick == null
                    ? (UnityEngine.Events.UnityAction)null
                    : delegate { try { pOnClick(); } catch (Exception e) { ExtLog.Warn("按钮回调异常: " + e.Message); } };

                object r = _plate.Invoke(null, new object[]
                {
                    pParent, pName, pText, pX, pY, pW, pH, cb, pColor, pFontSize
                });
                return r as Button;
            }
            catch (Exception e)
            {
                ExtLog.Debug("UiBridge.Plate 失败: " + (e.InnerException ?? e).Message);
                return null;
            }
        }

        /// <summary>在指定位置写字。失败返回 null。</summary>
        public static Text TextAt(Transform pParent, string pText, int pSize, TextAnchor pAnchor,
                                  Color pColor, float pX, float pY, float pW, float pH,
                                  bool pTitle = false)
        {
            EnsureInit();
            if (_textAt == null || pParent == null) return null;
            try
            {
                object role = pTitle && _roleTitle != null ? _roleTitle : (_roleBody ?? (object)0);
                object r = _textAt.Invoke(null, new object[]
                {
                    pParent, pText ?? string.Empty, pSize, pAnchor, pColor, pX, pY, pW, pH, role
                });
                return r as Text;
            }
            catch (Exception e)
            {
                ExtLog.Debug("UiBridge.TextAt 失败: " + (e.InnerException ?? e).Message);
                return null;
            }
        }

        /// <summary>横线分隔。</summary>
        public static Image Hairline(Transform pParent, float pX, float pY, float pW, Color pColor)
        {
            EnsureInit();
            if (_hairline == null || pParent == null) return null;
            try
            {
                object r = _hairline.Invoke(null, new object[] { pParent, pX, pY, pW, pColor });
                return r as Image;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>清空容器内的所有子控件。</summary>
        public static void Clear(Transform pParent)
        {
            EnsureInit();
            if (_clear == null || pParent == null) return;
            try { _clear.Invoke(null, new object[] { pParent }); }
            catch
            {
            }
        }
    }
}
