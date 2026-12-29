using System;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Events;
using NeoModLoader.General;
using NeoModLoader.General.UI.Tab;
using NeoModLoader.ui;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 劫掠测试笔刷：在宗法制工具栏（cn_patriarchal 页签）加一个「劫掠」按钮，
    /// 点一下进入笔刷模式，再点地图上的城市即可发动劫掠（方便观察测试）。
    ///
    /// 交互：
    ///   · 点**游牧城市** → 以该城为发起城，自动挑一个最肥的目标城
    ///   · 点**其他城市** → 找最近的游牧城市，由它来劫掠你点的这座城
    /// 笔刷发动会绕过「年度概率 / 关系门槛 / 冷却 / 兵力比」等软门槛（方便测试），
    /// 但仍走完整的 StartRaid 流程：传送、临时敌对、真打、按损失结算。
    /// ═══
    /// </summary>
    internal static class RaidBrush
    {
        private const string TabId = "cn_patriarchal";
        private const string ButtonId = "cn_patriarchal_raid";
        private const string TipTitle = "劫掠笔刷";
        private const string TipDescription = "点击开启或关闭劫掠笔刷。点游牧城市由该城出发；点其他城市会找最近的游牧城劫掠该城。绕过年度概率、关系、冷却、兵力等软门槛，仍走真实劫掠流程。";
        // 2026-12-29: Ext1-only button uses its own generated icon, with no vanilla fallback.
        private const string IconPath = "ui/Icons/ext1_custom/iconExt1Raid";

        private static bool _active;
        private static bool _buttonTried;
        private static float _nextButtonTry;

        public static bool Active { get { return _active; } }

        public static void Reset()
        {
            _active = false;
            _buttonTried = false;
            _nextButtonTry = 0f;
        }

        public static void Tick()
        {
            try
            {
                if (!_buttonTried)
                {
                    float now = Time.realtimeSinceStartup;
                    if (now < _nextButtonTry) return;
                    _nextButtonTry = now + 1f;
                    if (EnsureButton()) _buttonTried = true;
                }

                if (!_active) return;

                // 用原始输入读左键：游戏自己的 InputHelpers 已被笔刷模式屏蔽（防止点地图弹出国家详情）
                bool click = false;
                try { click = UnityEngine.Input.GetMouseButtonDown(0); } catch { }
                if (!click) return;

                // 点在 UI 上 → 不当成地图点击
                try
                {
                    if (EventSystem.current != null && EventSystem.current.IsPointerOverGameObject()) return;
                }
                catch { }

                WorldTile tile = null;
                try { tile = World.world.getMouseTilePosCachedFrame(); } catch { }
                if (tile == null) return;

                City city = null;
                try { if (tile.zone != null) city = tile.zone.city; } catch { }
                if (city == null)
                {
                    try { WorldTip.showNowTop("劫掠笔刷：此处没有城市。", false); } catch { }
                    return;
                }

                RaidSystem.TryBrushRaid(city);
            }
            catch (Exception e)
            {
                ExtLog.Debug("RaidBrush.Tick: " + e.Message);
            }
        }

        // ═══════════ 按钮 ═══════════

        private static bool EnsureButton()
        {
            try
            {
                PowerTabAsset asset = AssetManager.power_tab_library.get(TabId);
                if (asset == null) return false;

                PowersTab tab = asset.get_power_tab();
                if (tab == null) return false;

                if (tab.transform.Find(ButtonId) != null) return true;

            Sprite icon = null;
            try { icon = SpriteTextureLoader.getSprite(IconPath); } catch { }
            if (icon == null)
            {
                ExtLog.Warn("RaidBrush: Ext1原创图标未加载 " + IconPath);
                return false;
            }

                PowerButton button = PowerButtonCreator.CreateSimpleButton(
                    ButtonId, new UnityAction(Toggle), icon, tab.transform);

                TipButton tip = button.GetComponent<TipButton>();
                if (tip != null)
                {
                    // 2026-12-29: literal hover name/help; the old raw locale keys were absent.
                    tip.showOnClick = true;
                    tip.textOnClick = TipTitle;
                    tip.textOnClickDescription = TipDescription;
                    tip.text_description_2 = string.Empty;
                    tip.text_override_non_steam = string.Empty;
                    tip.description_override_non_steam = string.Empty;
                }
                // TipButton hover did not appear in the live run; use the working shared Tooltip bridge.
                Chinese_Name.ui.kit.UiRowTip.Attach(button.gameObject, TipTitle, TipDescription);

                tab.AddPowerButton("Default", button);
                tab.UpdateLayout();

                ExtLog.Info("RaidBrush: 已在宗法制工具栏加入「劫掠」笔刷");
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("RaidBrush.EnsureButton: " + e.Message);
                return false;
            }
        }

        private static void Toggle()
        {
            _active = !_active;
            try
            {
                WorldTip.showNowTop(_active
                    ? "劫掠笔刷：点击城市。游牧城市＝由它发动劫掠（自动选目标）；其他城市＝由最近的游牧城市来劫掠它。"
                    : "劫掠笔刷已关闭。", false);
            }
            catch { }
        }
    }
}
