using System;
using System.Reflection;
using NeoModLoader.General;
using NeoModLoader.General.UI.Tab;
using UnityEngine;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.UI;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 需求② 入口注入：在宗法制的底栏页签「宗法制」上追加一个「姓氏谱系」按钮，
    /// 与「天下年表」「史官简报」「模组设置」「模组介绍」并排。
    ///
    /// ═══ 正确的做法（照抄本体 PatriarchalPowerTab）═══
    ///
    /// 之前试错了两次：
    ///   ① 在窗口右上角硬塞按钮 —— 位置完全不对
    ///   ② 改 WindowMetaTab 页签 —— 那是窗口内的页签，不是底栏
    ///
    /// 本体实际上用的是 NML 的力量标签系统：
    ///
    ///   PowerTabAsset asset = AssetManager.power_tab_library.get("cn_patriarchal");
    ///   PowersTab tab = asset.get_power_tab();
    ///   PowerButton button = PowerButtonCreator.CreateSimpleButton(
    ///                           id, callback, icon, tab.transform);
    ///   tab.AddPowerButton("Default", button);      // NML 扩展方法
    ///   tab.UpdateLayout();                          // NML 扩展方法
    ///
    /// 扩展模块 直接往同一个 tab 追加按钮，排在「模组介绍」后面。
    /// </summary>
    internal static class SurnameTabPatch
    {
        private const string TabId = "cn_patriarchal";          // 宗法制的底栏页签
        private const string ButtonId = "ext1_surname_entry";   // 姓氏谱系
        private const string RegionButtonId = "ext1_region_entry"; // 查看大区
        private const string OverlayButtonId = "ext1_overlay_toggle"; // 显示大区（开关）
        private const string KingdomStateButtonId = "ext1_kingdom_state_entry"; // 王国状态（经济）

        // 2026-12-29: these four entries are Ext1-only features. Use only our own RD Flow icons;
        // never fall back to ZongFaZhi's original icons or vanilla game icons.
        private const string CustomIconDir = "ui/Icons/ext1_custom/";

        private static Sprite ResolveCustomIcon(string pId)
        {
            try
            {
                Sprite s = SpriteTextureLoader.getSprite(CustomIconDir + pId);
                if (s != null) return s;
                ExtLog.Warn("SurnameTab: Ext1原创图标未加载 " + CustomIconDir + pId);
            }
            catch (Exception e) { ExtLog.Warn("SurnameTab: 读取Ext1原创图标失败 " + pId + ": " + e.Message); }
            return null;
        }

        public static void Install()
        {
            // 入口按钮不依赖 Harmony，直接由 TickScan 在世界就绪后创建。
            // 保留 Install 供 ModClass 统一调用，便于以后改为 Harmony 钩子。
            ExtLog.Info("SurnameTab: 已登记，将在主界面就绪后向底栏追加按钮");
        }
        private static bool _done;
        private static bool _failed;
        private static int _tick;

        /// <summary>由 ModClass 的 World.Update 钩子驱动。</summary>
        public static void TickScan()
        {
            if (_done || _failed) return;

            try
            {
                _tick++;
                if (_tick % 30 != 0) return;   // 每约 0.5 秒试一次

                CanvasMain main = CanvasMain.instance;
                if (main == null) return;
                if (main.canvas_ui == null) return;
                if (World.world == null) return;

                if (TryAddButton()) _done = true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("SurnameTab.TickScan 异常: " + e.Message);
            }
        }

        private static bool TryAddButton()
        {
            // 取宗法制的页签
            PowersTab tab = null;
            try
            {
                PowerTabAsset asset = AssetManager.power_tab_library.get(TabId);
                if (asset == null)
                {
                    if (ExtLog.Verbose) ExtLog.Debug("SurnameTab: 尚未找到页签 " + TabId + "，继续等待");
                    return false;
                }
                tab = asset.get_power_tab();
            }
            catch (Exception e)
            {
                ExtLog.Warn("SurnameTab: 取页签失败 " + e.Message);
                _failed = true;
                return false;
            }

            if (tab == null) return false;

            bool surnameDone = tab.transform.Find(ButtonId) != null;
            bool overlayDone = tab.transform.Find(OverlayButtonId) != null;
            bool regionDone = tab.transform.Find(RegionButtonId) != null;
            bool kingdomStateDone = tab.transform.Find(KingdomStateButtonId) != null;
            if (surnameDone && overlayDone && regionDone && kingdomStateDone)
            {
                ExtLog.Debug("SurnameTab: 底栏按钮均已存在");
                return true;
            }

            try
            {
                Sprite icon = null;

                if (!surnameDone)
                {
                    icon = ResolveCustomIcon("iconExt1Lineage");
                    if (icon == null) return false;
                    PowerButton b1 = PowerButtonCreator.CreateSimpleButton(
                        ButtonId, OnClick, icon, tab.transform);
                    if (b1 != null)
                    {
                        SetupTip(b1, "姓氏谱系", "查看各姓氏人口、主要人物与所属政权；点击人物行可在地图上定位。");
                        InvokeExtension("AddPowerButton", tab, b1);
                        ExtLog.Info("SurnameTab: 姓氏谱系按钮已加入底栏");
                    }
                }

                if (!overlayDone)
                {
                    icon = ResolveCustomIcon("iconExt1RegionOverlay");
                    if (icon == null) return false;
                    PowerButton b2 = PowerButtonCreator.CreateSimpleButton(
                        OverlayButtonId, OnOverlayToggle, icon, tab.transform);
                    if (b2 != null)
                    {
                        SetupTip(b2, "显示大区", "在地图上按天下大区着色，便于观察地理格局；再次点击关闭。");
                        InvokeExtension("AddPowerButton", tab, b2);
                        ExtLog.Info("SurnameTab: 显示大区开关已加入底栏");
                    }
                }

                if (!regionDone)
                {
                    icon = ResolveCustomIcon("iconExt1RegionList");
                    if (icon == null) return false;
                    PowerButton b3 = PowerButtonCreator.CreateSimpleButton(
                        RegionButtonId, OnRegionClick, icon, tab.transform);
                    if (b3 != null)
                    {
                        SetupTip(b3, "查看大区", "打开天下大区，查看各大区的人口、城池与势力详情。");
                        InvokeExtension("AddPowerButton", tab, b3);
                        ExtLog.Info("SurnameTab: 查看大区按钮已加入底栏");
                    }
                }

                if (!kingdomStateDone)
                {
                    icon = ResolveCustomIcon("iconExt1KingdomState");
                    if (icon == null) return false;
                    PowerButton b4 = PowerButtonCreator.CreateSimpleButton(
                        KingdomStateButtonId, OnKingdomStateClick, icon, tab.transform);
                    if (b4 != null)
                    {
                        SetupTip(b4, "王国状态", "打开王国财政总览：查看现存王国的人口、国库、居民储蓄、税入、贫富差距与王朝阶段。");
                        InvokeExtension("AddPowerButton", tab, b4);
                        ExtLog.Info("SurnameTab: 王国状态按钮已加入底栏");
                    }
                }

                InvokeExtension("UpdateLayout", tab, null);

                bool allThere = tab.transform.Find(ButtonId) != null &&
                                tab.transform.Find(OverlayButtonId) != null &&
                                tab.transform.Find(RegionButtonId) != null &&
                                tab.transform.Find(KingdomStateButtonId) != null;
                return surnameDone || overlayDone || regionDone || allThere;
            }
            catch (Exception e)
            {
                ExtLog.Warn("SurnameTab: 添加按钮失败 " + (e.InnerException ?? e).Message);
                _failed = true;
                return false;
            }
        }

        private static void OnOverlayToggle()
        {
            try
            {
                bool on = GeoRegionMapPainter.ToggleOverlay();
                TryToast(on ? "已显示地理大区" : "已关闭地理大区");
            }
            catch (Exception e)
            {
                ExtLog.Warn("SurnameTab: 切换大区地图失败 " + e.Message);
            }
        }

        private static void SetupTip(PowerButton pButton, string pTitle, string pDesc)
        {
            TipButton tip = pButton.GetComponent<TipButton>();
            if (tip != null)
            {
                // Keep the original fields populated, but do not rely on the cloned NML template's hover wiring.
                tip.showOnClick = true;
                tip.textOnClick = pTitle;
                tip.textOnClickDescription = pDesc;
                tip.text_description_2 = string.Empty;
                tip.text_override_non_steam = string.Empty;
                tip.description_override_non_steam = string.Empty;
            }
            // 2026-12-29: TipButton hover did not appear on the cloned PowerButtons in live run.
            // Use the same original-mod Tooltip bridge already used by its working hover rows.
            Chinese_Name.ui.kit.UiRowTip.Attach(pButton.gameObject, pTitle, pDesc);
        }

        private static void OnRegionClick()
        {
            try
            {
                CanvasMain main = CanvasMain.instance;
                if (main == null || main.canvas_windows == null)
                {
                    TryToast("窗口尚未就绪，请进入世界后重试。");
                    return;
                }
                GeoRegionWindow.Open(main.canvas_windows.transform);
            }
            catch (Exception e)
            {
                ExtLog.Warn("SurnameTab: 打开天下大区失败 " + e.Message);
            }
        }

        private static void OnKingdomStateClick()
        {
            try
            {
                CanvasMain main = CanvasMain.instance;
                if (main == null || main.canvas_windows == null)
                {
                    TryToast("窗口尚未就绪，请进入世界后重试。");
                    return;
                }
                KingdomStateWindow.Open(main.canvas_windows.transform);
            }
            catch (Exception e)
            {
                ExtLog.Warn("SurnameTab: 打开王国状态失败 " + e.Message);
            }
        }

        /// <summary>
        /// 调用 NML 的 PowersTabExtension 扩展方法（静态）。
        /// 直接写 tab.AddPowerButton(...) 需要编译期引用 NML，
        /// 这里走反射以保持零编译期耦合。
        /// </summary>
        private static void InvokeExtension(string pMethod, PowersTab pTab, PowerButton pButton)
        {
            try
            {
                Type ext = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type t = a.GetType("NeoModLoader.General.UI.Tab.PowersTabExtension", false);
                    if (t != null) { ext = t; break; }
                }
                if (ext == null)
                {
                    ExtLog.Debug("SurnameTab: 未找到 PowersTabExtension");
                    return;
                }

                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                foreach (MethodInfo m in ext.GetMethods(flags))
                {
                    if (m.Name != pMethod) continue;
                    ParameterInfo[] ps = m.GetParameters();

                    if (ps.Length == 1 && pMethod == "UpdateLayout")
                    {
                        m.Invoke(null, new object[] { pTab });
                        return;
                    }
                    if (ps.Length == 3 && pMethod == "AddPowerButton")
                    {
                        m.Invoke(null, new object[] { pTab, "Default", pButton });
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("SurnameTab: 扩展方法 " + pMethod + " 调用失败 " + (e.InnerException ?? e).Message);
            }
        }

        private static void OnClick()
        {
            try
            {
                CanvasMain main = CanvasMain.instance;
                if (main == null || main.canvas_windows == null)
                {
                    TryToast("窗口尚未就绪，请进入世界后重试。");
                    return;
                }
                SurnameWindow.Open(main.canvas_windows.transform);
            }
            catch (Exception e)
            {
                ExtLog.Warn("SurnameTab: 打开姓氏谱系失败 " + e.Message);
            }
        }

        private static void TryToast(string pMsg)
        {
            try { WorldTip.showNowTop(pMsg, false); }
            catch { ExtLog.Warn(pMsg); }
        }
    }
}
