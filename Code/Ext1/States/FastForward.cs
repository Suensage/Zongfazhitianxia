using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using NeoModLoader.General;
using NeoModLoader.General.UI.Tab;
using NeoModLoader.ui;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 快进 10 年按钮（2026-12-16）：在宗法制工具栏加一个按钮，点一下以**游戏最快速度**
    /// （x40 / sonic，`WorldTimeScaleAsset` 里倍率最高的一档）跑到 10 年后自动恢复原速度。
    ///
    /// 交互：
    ///   · 点按钮：开始快进 → 记下当前速度/暂停状态 → 切到最快速度、取消暂停 → 到 年+10 自动恢复
    ///   · 快进中再点一次：取消（恢复原速度）
    ///   · 玩家自己暂停/改速度：自动结束快进（不改玩家的设置）
    ///   · 换档/重载：恢复原速度
    ///
    /// 不放弃渲染（是否跳过渲染由 PerfRenderProbe 测出渲染占比后再决定）。
    /// ═══
    /// </summary>
    internal static class FastForward
    {
        private const string TabId = "cn_patriarchal";
        private const string ButtonId = "cn_patriarchal_ff10";
        private const string TipTitle = "快进10年";
        private const string TipDescription = "以游戏最快速度向前推进10年，抵达后自动恢复原速度；再点一次可取消。中途自行暂停、调整速度或读档会结束快进。";
        // 2026-12-29: Ext1-only button uses its own generated icon, with no vanilla fallback.
        private const string IconPath = "ui/Icons/ext1_custom/iconExt1FastForward";

        /// <summary>快进年数。</summary>
        public const int FF_YEARS = 10;

        private static bool _active;
        private static int _startYear;
        private static int _targetYear;
        private static int _lastLoggedYear = -1;
        private static WorldTimeScaleAsset _prevAsset;
        private static WorldTimeScaleAsset _ffAsset;
        private static bool _prevPaused;

        private static bool _buttonTried;
        private static float _nextButtonTry;

        public static bool Active { get { return _active; } }
        public static int TargetYear { get { return _targetYear; } }

        public static void Reset()
        {
            if (_active)
            {
                try { RestoreSpeed(true); } catch { }
            }
            _active = false;
            _startYear = _targetYear = 0;
            _lastLoggedYear = -1;
            _prevAsset = _ffAsset = null;
            _prevPaused = false;
            _buttonTried = false;
            _nextButtonTry = 0f;
        }

        // ═══════════ 每帧（AfterWorldUpdate 调用）═══════════

        public static void Tick()
        {
            try
            {
                if (!_buttonTried)
                {
                    float now = Time.realtimeSinceStartup;
                    if (now >= _nextButtonTry)
                    {
                        _nextButtonTry = now + 1f;
                        if (EnsureButton()) _buttonTried = true;
                    }
                }

                if (!_active) return;

                // 世界/年份异常 → 结束
                if (World.world == null || Date.getCurrentYear() <= 0)
                {
                    Stop(false, true);
                    return;
                }

                int year = Date.getCurrentYear();

                // 到达目标年 → 完成
                if (year >= _targetYear)
                {
                    Stop(true, true);
                    return;
                }

                // 玩家自己暂停 → 结束（保留玩家暂停状态，只恢复速度档）
                bool paused = false;
                try { paused = Config.paused; } catch { }
                if (paused)
                {
                    Stop(false, false);
                    return;
                }

                // 玩家自己改了速度档 → 结束（不再改回）
                if (_ffAsset != null)
                {
                    bool same = false;
                    try { same = ReferenceEquals(Config.time_scale_asset, _ffAsset); } catch { }
                    if (!same)
                    {
                        _active = false;
                        _ffAsset = null;
                        _prevAsset = null;
                        _prevPaused = false;
                        ExtLog.Info("FastForward: 玩家自行改速 → 快进结束");
                        return;
                    }
                }

                if (year != _lastLoggedYear)
                {
                    _lastLoggedYear = year;
                    ExtLog.Info($"FastForward: 快进中 年 {year} / {_targetYear}（速度 {(_ffAsset != null ? _ffAsset.id : "?")}）");
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("FastForward.Tick: " + e.Message);
            }
        }

        // ═══════════ 开始 / 结束 ═══════════

        private static void Toggle()
        {
            if (_active)
            {
                Stop(false, false);
                return;
            }
            Start();
        }

        private static void Start()
        {
            try
            {
                if (World.world == null || World.world.map_stats == null)
                {
                    Tip("快进：先进入世界再点。");
                    return;
                }

                int year = Date.getCurrentYear();
                if (year <= 0)
                {
                    Tip("快进：还没有年份（世界未开始）。");
                    return;
                }

                WorldTimeScaleAsset fastest = FastestSpeed();
                if (fastest == null)
                {
                    Tip("快进：找不到可用的速度档。");
                    return;
                }

                _prevAsset = null;
                try { _prevAsset = Config.time_scale_asset; } catch { }
                try { _prevPaused = Config.paused; } catch { _prevPaused = false; }

                _startYear = year;
                _targetYear = year + FF_YEARS;
                _lastLoggedYear = -1;
                _ffAsset = fastest;

                // 切最快速度 + 取消暂停
                Config.setWorldSpeed(fastest, true);
                if (_prevPaused) Config.paused = false;

                _active = true;

                ExtLog.Info($"FastForward: 开始快进 {FF_YEARS} 年（年 {year} → {_targetYear}；速度档 {fastest.id} multiplier={fastest.multiplier} ticks={fastest.ticks}）");
                Tip($"快进 {FF_YEARS} 年：年 {year} → {_targetYear}（再点一次可取消）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("FastForward.Start: " + e.Message);
                _active = false;
            }
        }

        /// <summary>结束快进。pCompleted=到达目标年；pRestorePause=是否恢复开始前的暂停状态。</summary>
        private static void Stop(bool pCompleted, bool pRestorePause)
        {
            bool wasActive = _active;
            _active = false;
            int year = 0;
            try { year = Date.getCurrentYear(); } catch { }

            try { RestoreSpeed(pRestorePause); } catch { }

            if (!wasActive) return;

            if (pCompleted)
            {
                ExtLog.Info($"FastForward: 完成 → 年 {year}（已恢复原速度）");
                Tip($"已快进 {FF_YEARS} 年 → 年 {year}");
            }
            else
            {
                ExtLog.Info($"FastForward: 取消/中断 → 年 {year}（已恢复原速度）");
                Tip("已取消快进（恢复原速度）");
            }
        }

        private static void RestoreSpeed(bool pRestorePause)
        {
            try
            {
                WorldTimeScaleAsset cur = null;
                try { cur = Config.time_scale_asset; } catch { }
                if (_prevAsset != null && (cur == null || ReferenceEquals(cur, _ffAsset)))
                {
                    Config.setWorldSpeed(_prevAsset, true);
                }
            }
            catch { }
            try
            {
                if (pRestorePause && _prevPaused) Config.paused = true;
            }
            catch { }
            _ffAsset = null;
            _prevAsset = null;
            _prevPaused = false;
        }

        /// <summary>取倍率最高（倍率 × ticks 最大）的速度档；同倍率优先 sonic。</summary>
        private static WorldTimeScaleAsset FastestSpeed()
        {
            try
            {
                if (AssetManager.time_scales == null) return null;
                List<WorldTimeScaleAsset> list = null;
                try { list = AssetManager.time_scales.list; } catch { }
                if (list == null) return null;

                WorldTimeScaleAsset best = null;
                double bestScore = -1;
                for (int i = 0; i < list.Count; i++)
                {
                    WorldTimeScaleAsset a = list[i];
                    if (a == null) continue;
                    int ticks = a.ticks > 0 ? a.ticks : 1;
                    double score = (double)a.multiplier * ticks;
                    if (a.sonic) score += 0.001;   // 同分优先 sonic
                    if (score > bestScore) { bestScore = score; best = a; }
                }
                return best;
            }
            catch { return null; }
        }

        private static void Tip(string pMsg)
        {
            try { WorldTip.showNowTop(pMsg, false); } catch { }
        }

        // ═══════════ 工具栏按钮 ═══════════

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
                ExtLog.Warn("FastForward: Ext1原创图标未加载 " + IconPath);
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

                ExtLog.Info("FastForward: 已在宗法制工具栏加入「快进10年」按钮");
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("FastForward.EnsureButton: " + e.Message);
                return false;
            }
        }
    }
}
