using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 地理大区地图填色（v8 —— 独立自绘层）。
    ///
    /// ═══ 为什么放弃 ZoneCalculator ═══
    ///
    /// 试过多条路线全部失效：
    ///   · 直接写 pixels + updatePixels    → MapLayer.draw 因 sprRnd.enabled==false 直接 return
    ///   · prefix 跳过原版                  → 渲染器被 checkAutoDisable 关掉
    ///   · postfix 覆盖                     → 原版 clearDrawnZones / updatePixels 时机难控
    ///   · applyMetaColorsToZone*           → 同样受渲染器开关影响
    ///
    /// ═══ 本版方案：完全独立 ═══
    ///
    /// 自己创建 GameObject + SpriteRenderer + Texture2D，
    /// 挂在 world_layer 的父节点下，transform 照抄 world_layer，
    /// 这样坐标与世界层完全对齐。
    ///
    /// 每帧（由 CanvasMain.Update 驱动）检查是否需要重绘，
    /// 只在开关打开或数据变化时刷新纹理，平时零开销。
    /// </summary>
    internal static class GeoRegionMapPainter
    {
        private static bool _installed;

        public static bool OverlayOn { get; set; }
        public static List<GeoRegion.Area> Areas { get; private set; }
        public static GeoRegion.Area Selected { get; set; }

        // ── 自绘层 ──
        private static GameObject _go;
        private static SpriteRenderer _sr;
        private static Texture2D _tex;
        private static Color32[] _buf;
        private static int _w, _h;
        private static bool _needRefresh = true;
        private static int _lastYear = int.MinValue;
        // 年度任务错峰（2026-12-16）：年度集中帧实测 370ms（Money 226 + Economy 151 + …）→ 分 4 帧做
        private static int _annualPhaseYear = int.MinValue;
        private static int _annualPhase = 0;
        private static int _lastWorldLand;
        private static float _lastSelectedHash = float.NaN;

        public static void Install(Harmony pHarmony)
        {
            // 不需要任何 Harmony patch，纯自绘。
            // 驱动由 ModClass 的 CanvasMain.Update 钩子调用 Tick()。
            _installed = true;
            ExtLog.Info("GeoRegionMapPainter: 独立自绘层就绪（无需 patch 原版）");
        }

        // ═══════════ 开关 ═══════════

        public static bool ToggleOverlay()
        {
            if (OverlayOn)
            {
                OverlayOn = false;
                Hide();
                RestoreOtherLayers();
                ExtLog.Info("GeoRegionMapPainter: 关闭大区地图");
                return false;
            }

            // ★ 打开前必须确认世界一致
            EnsureWorldConsistent("ToggleOverlay");

            // ═══ 优先复用预计算结果 ═══
            // 若后台已经算好（_prewarmDone），这里直接使用，**零耗时**打开。
            if (Areas == null || !_prewarmDone)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                if (!BuildAreas())
                {
                    try { WorldTip.showNowTop("大区计算失败，请确认已进入世界", false); } catch { }
                    return false;
                }
                _prewarmDone = true;
                ExtLog.Info($"GeoRegionMapPainter: 现场计算耗时 {sw.ElapsedMilliseconds}ms（预热未完成）");
            }
            else
            {
                // 只刷新随时间变化的属性（王国数、启用状态），不重新划分
                var sw = System.Diagnostics.Stopwatch.StartNew();
                GeoRegion.CountPolities(Areas);
                GeoRegion.MarkEnabled(Areas);
                ExtLog.Info($"GeoRegionMapPainter: 复用预热结果（刷新统计 {sw.ElapsedMilliseconds}ms）");
            }

            OverlayOn = true;
            _needRefresh = true;
            HideOtherLayers();
            ExtLog.Info($"GeoRegionMapPainter: 开启大区地图（{CountMain()} 块，已隐藏其它图层）");
            return true;
        }

        public static bool BuildAreas()
        {
            try
            {
                if (World.world == null || World.world.zone_calculator == null) return false;

                int worldLand = GeoRegion.WorldLand();
                if (worldLand <= 0) return false;

                Areas = GeoRegion.GetShared(worldLand);
                GeoRegion.CountPolities(Areas);
                GeoRegion.NameByCities(Areas);
                GeoRegion.MarkEnabled(Areas);

                _lastWorldLand = worldLand;
                _lastYear = Date.getCurrentYear();
                _needRefresh = true;
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Warn("GeoRegionMapPainter.BuildAreas 异常: " + e.Message);
                return false;
            }
        }

        private static int CountMain()
        {
            int n = 0;
            if (Areas != null) foreach (GeoRegion.Area a in Areas) if (!a.isFragment) n++;
            return n;
        }

        public static void Refresh()
        {
            _needRefresh = true;
        }

        // ═══════════ 每帧驱动 ═══════════

        /// <summary>由 ModClass 每帧调用。</summary>
        /// <summary>每帧入口（PerfProbe 计时包装）。</summary>
        public static void Tick()
        {
            PerfProbe.FrameBegin();
            try { TickInner(); }
            finally { PerfProbe.FrameEnd(); }
        }

        private static void TickInner()
        {
            try
            {
                if (World.world == null || World.world.map_stats == null) { Hide(); return; }

                // ★ 每次进入都先检查世界是否切换（防止沿用上一个存档的缓存）
                EnsureWorldConsistent("Tick");

                // 年度任务错峰：phase 0 = 归化度/商业/殖民地；1 = 据点 + 国家性质；2 = 金钱外交；3 = 经济；4 = 联盟；5 = 官道网络
                try
                {
                    int py = Date.getCurrentYear();
                    if (py != _annualPhaseYear) { _annualPhaseYear = py; _annualPhase = 0; }
                    else if (_annualPhase < 60) _annualPhase++;
                }
                catch { }

                // 殖民地（需求21）：处理捕获队列（City.setKingdom 记下的「易主到商业国/殖民地」的城）→ 建殖民地
                PerfProbe.Run("ColonySystem.FrameTick", () => { ZongFaZhiExt.States.ColonySystem.FrameTick(); }, "殖民地捕获队列失败 ");

                // ═══ 城市档位年度刷新 ═══
                // 必须放在这里（而非下面的 OverlayOn 分支里）：
                // 否则玩家不开「显示大区」就永远不会算档位。
                PerfProbe.Run("CityNaturalization.AnnualRefresh", () => { ZongFaZhiExt.Cities.CityNaturalization.AnnualRefresh(); }, "城市归化度刷新失败 ");

                // 商业国家：年度兜底（多城 → 拆邦），必须放在国家性质年度刷新之前
                PerfProbe.Run("CommercialStateSystem.Tick", () => { ZongFaZhiExt.States.CommercialStateSystem.Tick(); }, "商业国家推进失败 ");

                // 殖民地（需求21）：纳贡 / 人口迁移 / 军输 / 每 25 年续约（2026-12-15 改为续约制；在 StateKind 年度刷新之前）
                PerfProbe.Run("ColonySystem.Tick", () => { ZongFaZhiExt.States.ColonySystem.Tick(); }, "殖民地年度推进失败 ");

                // 据点（需求22）：驻军抽调 / 居民超限迁出 / 诊断（在 StateKind 年度刷新之前）
                if (_annualPhase >= 1)
                {
                    PerfProbe.Run("StrongholdSystem.Tick", () => { ZongFaZhiExt.Cities.StrongholdSystem.Tick(); }, "据点年度推进失败 ");
                }

                // 金钱外交 / 战争财政（需求23）：赔款 → 求和 → 盟友援助 → 赠礼 → 军费
                if (_annualPhase >= 2)
                {
                    PerfProbe.Run("MoneyDiplomacySystem.Tick", () => { ZongFaZhiExt.States.MoneyDiplomacySystem.Tick(); }, "金钱外交年度推进失败 ");
                }

                // 国家种类：给尚未判定的王国做一次自动判定（含城市性质年度重算）
                if (_annualPhase >= 1)
                {
                    PerfProbe.Run("StateKindSystem.Tick", () => { ZongFaZhiExt.States.StateKindSystem.Tick(); }, "国家种类推进失败 ");
                }

                // 商业城市：建城第一年结束 → 启动金（人口 × 10 gold）
                PerfProbe.Run("CommercialCitySystem.AnnualTick", () => { ZongFaZhiExt.Cities.CommercialCitySystem.AnnualTick(); }, "商业城市年度结算失败 ");

                // 游牧城市规则：每年迁都 / 超上限弃城
                PerfProbe.Run("NomadSystem.Tick", () => { ZongFaZhiExt.States.NomadSystem.Tick(); }, "游牧城市规则失败 ");

                // 劫掠测试笔刷（宗法制工具栏按钮 + 点击城市）
                PerfProbe.Run("RaidBrush.Tick", () => { ZongFaZhiExt.States.RaidBrush.Tick(); }, "劫掠笔刷失败 ");

                // 劫掠系统：年度发动评估 + 结算检查
                PerfProbe.Run("RaidSystem.Tick", () => { ZongFaZhiExt.States.RaidSystem.Tick(); }, "劫掠推进失败 ");
                PerfProbe.Run("RaidSystem.AnnualTick", () => { ZongFaZhiExt.States.RaidSystem.AnnualTick(); }, "劫掠年度评估失败 ");

                // 流寇政权（2026-12-20）：年度 tick（起事/招募/粮/扎寨/继位/灭/建国）+ 劫掠超时轮询
                PerfProbe.Run("BanditSystem.Tick", () => { ZongFaZhiExt.States.BanditSystem.Tick(); }, "流寇系统推进失败 ");

                // 国家关系 7 态（好感度）：刷新状态与摘要
                PerfProbe.Run("OpinionSystem.Tick", () => { ZongFaZhiExt.States.OpinionSystem.Tick(); }, "好感度刷新失败 ");

                // 畜牧系统：领地约束 + 年度淘汰
                PerfProbe.Run("LivestockSystem.Tick", () => { ZongFaZhiExt.States.LivestockSystem.Tick(); }, "畜牧系统推进失败 ");
                PerfProbe.Run("LivestockSystem.AnnualTick", () => { ZongFaZhiExt.States.LivestockSystem.AnnualTick(); }, "畜牧年度结算失败 ");

                // 游牧经济：畜牧口粮 / 战时掠夺
                PerfProbe.Run("NomadEconomy.Tick", () => { ZongFaZhiExt.States.NomadEconomy.Tick(); }, "游牧经济推进失败 ");

                // 经济系统：年度快照 / 同国调拨 / 市场买卖（内部按滚年触发）
                PerfProbe.Run("EconomySystem.Tick", () => { ZongFaZhiExt.Economy.EconomySystem.Tick(); }, "经济系统推进失败 ");
                if (_annualPhase >= 3)
                {
                    PerfProbe.Run("EconomySystem.AnnualTick", () => { ZongFaZhiExt.Economy.EconomySystem.AnnualTick(); }, "经济年度结算失败 ");
                }

                // 联盟稳定度（2026-12-16）：年度 结算（钱/经济之后；覆盖强制型联盟）
                if (_annualPhase >= 4)
                {
                    PerfProbe.Run("AllianceStability.Tick", () => { ZongFaZhiExt.States.AllianceStability.Tick(); }, "联盟稳定度结算失败 ");
                }

                // 官道网络（2026-12-17）：同国城际官道——年度配对/入队/贯通记录（在联盟之后，错峰 phase 5）
                if (_annualPhase >= 5)
                {
                    PerfProbe.Run("RoadNetwork.AnnualTick", () => { ZongFaZhiExt.States.RoadNetworkSystem.AnnualTick(); }, "官道网络年度推进失败 ");
                }

                // 每帧推进耕地规划（内部按城 5 秒节流）
                PerfProbe.Run("FarmPlotPlanner.Tick", () => { ZongFaZhiExt.Farms.FarmPlotPlanner.Tick(); }, "耕地规划失败 ");

                // 每帧推进都尉决斗
                PerfProbe.Run("MilitaryOfficerRebellion.Tick", () => { ZongFaZhiExt.Cities.MilitaryOfficerRebellion.Tick(); }, "都尉决斗推进失败 ");

                // 每帧兜底：清理无主/无普通城的据点（2026-12-15）
                PerfProbe.Run("StrongholdSystem.FrameTick", () => { ZongFaZhiExt.Cities.StrongholdSystem.FrameTick(); }, "据点兜底清理失败 ");
                // 每帧兜底：无主空城清理（2026-12-19，105 年襄阳 无主城 NRE）
                PerfProbe.Run("NeutralCityGuardSystem.FrameTick", () => { ZongFaZhiExt.Cities.NeutralCityGuardSystem.FrameTick(); }, "无主空城兜底清理失败 ");

                // 军队跟随系统的年度清理
                PerfProbe.Run("ArmyFollowSystem.AnnualCleanup", () => { ZongFaZhiExt.Armies.ArmyFollowSystem.AnnualCleanup(); }, "军队跟随清理失败 ");

                // ═══ 后台预计算 ═══
                // 即使开关没打开，也在空闲时把大区算好，
                // 这样点「显示大区」时是**瞬间**完成，不再是打开才算。
                if (!OverlayOn)
                {
                    PerfProbe.Run("GeoRegion.Prewarm", PrewarmTick, "大区预计算失败");
                    return;
                }

                // 数据变化检测：只有年份变了才重算（不再每次 Refresh 都算）
                int year = Date.getCurrentYear();
                if (year != _lastYear && Areas == null)
                {
                    if (!BuildAreas()) return;
                    _needRefresh = true;
                }

                EnsureLayer();
                if (_sr == null) return;

                if (_needRefresh)
                {
                    _needRefresh = false;
                    Paint();
                }

                // 跟随地图变换
                SyncTransform();

                // 确保可见：GO 激活 + 渲染器启用
                if (_go != null && !_go.activeSelf) _go.SetActive(true);
                if (_sr != null && !_sr.enabled) _sr.enabled = true;

                // 每帧压住其它图层（游戏会周期性重新启用它们）
                HideOtherLayers();

                // 每帧隐藏原版王国/联盟名牌
                try { GeoRegionNameplates.Tick(); }
                catch (Exception te) { ExtLog.Debug("GeoRegionMapPainter: 名牌Tick " + te.Message); }

            }
            catch (Exception e)
            {
                ExtLog.Debug("GeoRegionMapPainter.Tick: " + e.Message);
            }
        }

        // ═══════════ 后台预计算 ═══════════

        private static int _prewarmCooldown;
        private static bool _prewarmDone;
        private static int _prewarmForWorldHash;
        private static bool _bigMapSkipLogged;
        /// <summary>地图总格数达到此值 → 不做加载后预计算（大区划分按陆地格数 O(n)，768 图实测 2.4 秒）。</summary>
        private const long MAX_PREWARM_CELLS = 512L * 512L;

        // 周期性重算计时（秒）
        private static float _lastComputeTime = -999f;
        /// <summary>周期刷新间隔（秒）。大区计算较重，改为 60 秒一次。</summary>
        private const float RECOMPUTE_INTERVAL = 300f;

        /// <summary>
        /// 后台计算：**载入存档时算一次，之后每 5 秒最多算一次**。
        ///
        /// ═══ 为什么不能每帧算 ═══
        /// 2048×2048 地图有 182 万可通行陆地，划分 + 切分会占用主线程数秒。
        /// 每帧触发 = 游戏必定卡死。
        ///
        /// ═══ 本版策略 ═══
        ///   · 世界切换后等 2 秒（避开加载高峰）算一次
        ///   · 之后每 5 秒最多重新算一次
        ///   · 只在「开关打开」或「统计需要」时才会真正重算，
        ///     平时即便计时到了也不做事
        /// ═══
        /// </summary>
        private static void PrewarmTick()
        {
            // 已经有数据 → 检查是否该周期重算（仅当开关打开时才重算）
            if (_prewarmDone)
            {
                if (!OverlayOn) return;

                float now = Time.realtimeSinceStartup;
                if (now - _lastComputeTime < RECOMPUTE_INTERVAL) return;

                _lastComputeTime = now;
                var sw0 = System.Diagnostics.Stopwatch.StartNew();
                GeoRegion.CountPolities(Areas);
                GeoRegion.MarkEnabled(Areas);
                _needRefresh = true;
                ExtLog.Info($"GeoRegionMapPainter: 周期刷新统计（{sw0.ElapsedMilliseconds}ms）");
                return;
            }

            if (_prewarmCooldown > 0) { _prewarmCooldown--; return; }

            // 2026-12-16：大地图（≥512×512）不在加载后自动预计算 ——
            //   大区划分按陆地格数 O(n)：768×768（32 万陆地）实测 2.4 秒，加载后立刻卡一下（HANG gap=2439ms）。
            //   改为：仅当玩家打开「显示大区」时再算（ToggleOverlay 里 Areas==null 会走 BuildAreas）。
            try
            {
                WorldTile[,] tm = World.world.tiles_map;
                if (tm != null && (long)tm.GetLength(0) * tm.GetLength(1) >= MAX_PREWARM_CELLS)
                {
                    if (!_bigMapSkipLogged)
                    {
                        _bigMapSkipLogged = true;
                        ExtLog.Info($"GeoRegionMapPainter: 大地图 {tm.GetLength(0)}x{tm.GetLength(1)} → 跳过加载后预计算（打开「显示大区」时再算，约 1–3 秒）");
                    }
                    return;
                }
            }
            catch { }

            // 首次计算
            ExtLog.Info("GeoRegionMapPainter: 开始计算大区（世界加载后首次）…");
            var sw = System.Diagnostics.Stopwatch.StartNew();

            if (BuildAreas())
            {
                _prewarmDone = true;
                _needRefresh = true;
                _lastComputeTime = Time.realtimeSinceStartup;
                ExtLog.Info($"GeoRegionMapPainter: 大区计算完成（{sw.ElapsedMilliseconds}ms），点开关即时显示");
            }
            else
            {
                _prewarmCooldown = 300;   // 失败就 5 秒后再试
            }
        }

        /// <summary>
        /// 世界身份指纹：换存档/读档/换地图时必定变化。
        ///
        /// ═══ 为什么不用 MapBox.width + 地图名 ═══
        /// 两个不同存档可能尺寸相同、地图名都叫 "worldbox"，
        /// 那样会被误判为「同一个世界」，继续沿用上一个存档的大区数据 ——
        /// 这正是之前「数据混在一起」的原因。
        ///
        /// ═══ 本版指纹 ═══
        ///   · tiles_map 的实例引用（换档必定是新对象）
        ///   · tiles_list 长度
        ///   · 地图尺寸
        ///   · 第一个非空格子的坐标/类型（兜底扰动）
        /// ═══
        /// </summary>
        private static int computeWorldHash()
        {
            try
            {
                MapBox m = World.world;
                if (m == null) return 0;

                WorldTile[,] tmap = m.tiles_map;
                if (tmap == null) return 0;

                unchecked
                {
                    // 关键：tiles_map 的对象引用哈希（换档必变）
                    int h = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(tmap);

                    h = h * 397 ^ tmap.GetLength(0);
                    h = h * 397 ^ tmap.GetLength(1);

                    WorldTile[] list = m.tiles_list;
                    if (list != null) h = h * 397 ^ list.Length;

                    // 采样扰动：地图左上角第一个可用格的位置
                    try
                    {
                        int w = tmap.GetLength(0), hh = tmap.GetLength(1);
                        WorldTile probe = tmap[0, 0];
                        if (probe == null && w > 1 && hh > 1) probe = tmap[1, 1];
                        if (probe != null)
                        {
                            h = h * 397 ^ probe.x;
                            h = h * 397 ^ probe.y;
                        }
                    }
                    catch { }

                    return h;
                }
            }
            catch { return 0; }
        }

        /// <summary>当前缓存对应的世界指纹。</summary>
        private static int _cachedWorldHash;

        /// <summary>
        /// 检查世界是否变化；变了就清掉所有跨存档缓存。
        ///
        /// 必须在每个入口（Tick / ToggleOverlay / 窗口打开）调用。
        /// </summary>
        public static bool EnsureWorldConsistent(string pCaller)
        {
            int now = computeWorldHash();
            if (now == 0) return false;

            if (now == _cachedWorldHash) return true;

            // ── 世界变了：彻底重置 ──
            ExtLog.Info($"GeoRegionMapPainter: 检测到世界切换（{pCaller}），清理全部缓存 " +
                        $"[旧指纹={_cachedWorldHash}, 新指纹={now}]");

            _cachedWorldHash = now;

            // 数据
            Areas = null;
            Selected = null;

            // 预热状态
            _prewarmDone = false;
            _prewarmForWorldHash = now;
            _prewarmCooldown = 180;    // 给新存档 3 秒加载缓冲

            // 纹理与渲染
            if (_tex != null)
            {
                try { UnityEngine.Object.Destroy(_tex); } catch { }
                _tex = null;
            }
            _buf = null;
            _w = 0;
            _h = 0;

            if (_go != null)
            {
                try { UnityEngine.Object.Destroy(_go); } catch { }
                _go = null;
                _sr = null;
            }

            // 其它缓存
            _needRefresh = true;
            _lastYear = int.MinValue;
            _lastWorldLand = 0;
            _lastSelectedHash = float.NaN;
            _lastDiag = null;
            _savedRenderers.Clear();

            // ★ 清掉共享大区缓存：换世界后所有入口必须重算，
            //   否则「显示大区」与「天下大区」会用不同批数据。
            GeoRegion.InvalidateShared();

            // 简报筛选也跟着重置
            try { BriefingRegionFilter.Reset(); } catch { }

            return false;
        }

        // ═══════════ 图层创建 ═══════════

        private static void EnsureLayer()
        {
            if (_sr != null && _go != null) return;

            // 逐项诊断失败原因
            MapBox map = World.world;
            if (map == null) { DiagOnce("World.world 为 null"); return; }
            if (map.world_layer == null) { DiagOnce("world_layer 为 null"); return; }

            SpriteRenderer refSr = map.world_layer.sprRnd;
            if (refSr == null) { DiagOnce("world_layer.sprRnd 为 null"); return; }

            Transform parent = refSr.transform.parent;
            if (parent == null) { DiagOnce("sprRnd.transform.parent 为 null，挂到根节点"); parent = null; }

            _go = new GameObject("Ext1_GeoRegionLayer");
            if (parent != null) _go.transform.SetParent(parent, false);

            _sr = _go.AddComponent<SpriteRenderer>();
            _sr.sortingLayerName = refSr.sortingLayerName;
            _sr.sortingOrder = refSr.sortingOrder + 50;
            _sr.color = new Color(1f, 1f, 1f, 1f);

            // ★ 关键：复制参照层的材质。
            // 原版 MapLayer 是场景 prefab，自带 LibraryMaterials 里的材质（mat_world_object 等）。
            // 我们 new 出来的 SpriteRenderer 用的是默认 Sprite 材质，
            // 在游戏的渲染配置下可能完全不可见。
            try
            {
                if (refSr.sharedMaterial != null)
                {
                    _sr.sharedMaterial = refSr.sharedMaterial;
                    ExtLog.Info("GeoRegionMapPainter: 已复制材质 " + refSr.sharedMaterial.name);
                }
                else if (refSr.material != null)
                {
                    _sr.material = refSr.material;
                    ExtLog.Info("GeoRegionMapPainter: 已复制材质(instance) " + refSr.material.name);
                }
                else
                {
                    ExtLog.Warn("GeoRegionMapPainter: 参照层无材质");
                }
            }
            catch (Exception e)
            {
                ExtLog.Warn("GeoRegionMapPainter: 复制材质失败 " + e.Message);
            }

            _sr.enabled = false;

            _needRefresh = true;
            ExtLog.Info($"GeoRegionMapPainter: 自绘层创建 父={parent?.name ?? "根"}，sortingLayer=[{_sr.sortingLayerName}], refOrder={refSr.sortingOrder}");
        }

        private static string _lastDiag;
        private static void DiagOnce(string pMsg)
        {
            if (_lastDiag == pMsg) return;
            _lastDiag = pMsg;
            ExtLog.Warn("GeoRegionMapPainter: 无法创建自绘层 —— " + pMsg);
        }

        private static void SyncTransform()
        {
            try
            {
                MapBox map = World.world;
                if (map == null || map.world_layer == null) return;
                SpriteRenderer refSr = map.world_layer.sprRnd;
                if (refSr == null || _go == null) return;

                // 完全照抄世界层的 transform（位置/旋转/缩放）
                Transform r = refSr.transform;
                _go.transform.position = r.position;
                _go.transform.rotation = r.rotation;
                _go.transform.localScale = r.localScale;

                // sortingOrder 用参照层之上一个较大步长，避免被其它层盖住
                if (_sr != null)
                {
                    int want = refSr.sortingOrder + 50;
                    if (_sr.sortingOrder != want) _sr.sortingOrder = want;
                    if (_sr.sortingLayerName != refSr.sortingLayerName)
                        _sr.sortingLayerName = refSr.sortingLayerName;
                }

                if (Time.frameCount % 300 == 0)
                {
                    string matName = "无";
                    try
                    {
                        Material m = _sr.sharedMaterial ?? _sr.material;
                        if (m != null) matName = m.name + (m.shader != null ? "/" + m.shader.name : "");
                    }
                    catch { }

                    string refMat = "无";
                    try
                    {
                        Material m = refSr.sharedMaterial;
                        if (m != null) refMat = m.name;
                    }
                    catch { }

                    ExtLog.Info($"GeoRegionMapPainter: 状态 pos={r.position} scale={r.localScale} " +
                                $"layer=[{refSr.sortingLayerName}]/{refSr.sortingOrder} → [{_sr.sortingLayerName}]/{_sr.sortingOrder} " +
                                $"enabled={_sr.enabled} active={_go.activeInHierarchy} " +
                                $"mat=[{matName}] refMat=[{refMat}] " +
                                $"sprite={(_sr.sprite != null ? _sr.sprite.rect.size.ToString() : "无")}");

                    // 同时打印相机信息
                    try
                    {
                        Camera cam = Camera.main;
                        if (cam == null)
                        {
                            GameObject mg = GameObject.Find("MapBox");
                        }
                        if (cam != null)
                            ExtLog.Info($"GeoRegionMapPainter: 相机 pos={cam.transform.position} size={cam.orthographicSize} " +
                                        $"ortho={cam.orthographic} near={cam.nearClipPlane} far={cam.farClipPlane} " +
                                        $"cullingMask={cam.cullingMask} myLayer={_go.layer}");
                        else
                            ExtLog.Warn("GeoRegionMapPainter: Camera.main 为 null");
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void Hide()
        {
            // 只关渲染器，不动 GameObject，避免下次激活时的额外开销与状态问题
            if (_sr != null) _sr.enabled = false;

            // ★ 关闭大区视图：销毁大区名牌 + 恢复原版王国/联盟名牌
            try { GeoRegionNameplates.Hide(); }
            catch (Exception e) { ExtLog.Warn("GeoRegionMapPainter: 名牌隐藏失败 " + e.Message); }
        }

        private static void Show()
        {
            if (_go != null && !_go.activeSelf) _go.SetActive(true);
            if (_sr != null) _sr.enabled = true;
        }

        // ═══════════ 纹理绘制 ═══════════

        private static void Paint()
        {
            if (Areas == null || Areas.Count == 0) return;
            if (_sr == null) return;

            // ★ 关键修正：纹理尺寸必须与「参照世界层 sprite」完全一致，
            //   否则 sprite 的显示尺寸不同，贴图会缩在一角。
            //
            //   之前用 MapBox.width/height（2048×2048）建纹理，
            //   但世界层的 sprite 实际是 256×256（被 transform scale 放大），
            //   两者空间尺寸不一致 → 渲染偏离。
            Sprite refSprite = null;
            SpriteRenderer refSr = null;
            try
            {
                MapBox map = World.world;
                if (map != null && map.world_layer != null)
                {
                    refSr = map.world_layer.sprRnd;
                    if (refSr != null) refSprite = refSr.sprite;
                }
            }
            catch { }

            int w = MapBox.width;
            int h = MapBox.height;

            // ★ 以 tiles_map 实际尺寸为准（MapBox.width/height 可能与它不一致）
            WorldTile[,] tmap0 = World.world != null ? World.world.tiles_map : null;
            if (tmap0 != null)
            {
                w = tmap0.GetLength(0);
                h = tmap0.GetLength(1);
            }

            // 若参照 sprite 存在且尺寸合理，优先用它的像素尺寸
            if (refSprite != null)
            {
                int rw = Mathf.RoundToInt(refSprite.rect.width);
                int rh = Mathf.RoundToInt(refSprite.rect.height);
                if (rw > 0 && rh > 0) { w = rw; h = rh; }
            }

            if (w <= 0 || h <= 0) return;

            // 尺寸变化 → 重建纹理
            if (_tex == null || _w != w || _h != h)
            {
                if (_tex != null) UnityEngine.Object.Destroy(_tex);

                _w = w;
                _h = h;
                _tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                _tex.filterMode = FilterMode.Point;
                _tex.wrapMode = TextureWrapMode.Clamp;

                float ppu = 1f;
                Vector2 pivot = new Vector2(0f, 0f);
                if (refSprite != null)
                {
                    ppu = refSprite.pixelsPerUnit;
                    pivot = refSprite.pivot / refSprite.rect.size;   // 归一化 pivot
                }
                ExtLog.Info($"GeoRegionMapPainter: 纹理 {w}x{h}，参照 sprite ppu={ppu} pivot={pivot} " +
                            $"(地图格 {MapBox.width}x{MapBox.height})");

                var sprite = Sprite.Create(_tex, new Rect(0, 0, w, h), pivot, ppu);
                _sr.sprite = sprite;
                _buf = new Color32[w * h];
                ExtLog.Info($"GeoRegionMapPainter: 纹理 {w}x{h} 已创建 (pivot={pivot}, ppu={ppu})");
            }

            // 清空
            var clear = new Color32(0, 0, 0, 0);
            for (int i = 0; i < _buf.Length; i++) _buf[i] = clear;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            float tClear = sw.ElapsedMilliseconds;

            // ═══ 尺寸概念 ═══
            //   mapW/mapH  = tiles_map 实际格数（用 GetLength，不用 MapBox.width）
            //   _w/_h      = 纹理像素尺寸
            WorldTile[,] tmap = World.world != null ? World.world.tiles_map : null;
            int mapW = tmap != null ? tmap.GetLength(0) : MapBox.width;
            int mapH = tmap != null ? tmap.GetLength(1) : MapBox.height;
            if (mapW <= 0 || mapH <= 0) return;

            float scaleX = (float)_w / mapW;
            float scaleY = (float)_h / mapH;

            var idArea = new int[_buf.Length];   // 0 = 无归属，否则 areaIndex+1
            int mapped = 0;

            var areaIndex = new Dictionary<GeoRegion.Area, int>();
            for (int i = 0; i < Areas.Count; i++) areaIndex[Areas[i]] = i + 1;

            foreach (GeoRegion.Area a in Areas)
            {
                if (a.isFragment || a.tiles == null) continue;
                int idx = areaIndex[a];
                for (int i = 0; i < a.tiles.Count; i++)
                {
                    WorldTile t = a.tiles[i];
                    if (t == null) continue;

                    int px = (int)(t.x * scaleX);
                    int py = (int)(t.y * scaleY);
                    if (px < 0 || py < 0 || px >= _w || py >= _h) continue;

                    int id = py * _w + px;
                    idArea[id] = idx;
                    mapped++;
                }
            }

            if (mapped == 0)
            {
                ExtLog.Warn("GeoRegionMapPainter: 没有任何格子映射到像素（坐标越界？）");
            }

            // 诊断：打印各大区实际格数（找数据丢失）
            if (Time.frameCount % 600 == 0 || mapped < 100000)
            {
                // 同时统计格子坐标的实际范围
                int minTx = int.MaxValue, maxTx = int.MinValue;
                int minTy = int.MaxValue, maxTy = int.MinValue;
                foreach (GeoRegion.Area a in Areas)
                {
                    if (a.isFragment || a.tiles == null) continue;
                    for (int i = 0; i < a.tiles.Count; i++)
                    {
                        WorldTile t = a.tiles[i];
                        if (t == null) continue;
                        if (t.x < minTx) minTx = t.x;
                        if (t.x > maxTx) maxTx = t.x;
                        if (t.y < minTy) minTy = t.y;
                        if (t.y > maxTy) maxTy = t.y;
                    }
                }

                ExtLog.Info($"GeoRegionMapPainter: 坐标诊断 格子x范围=[{minTx},{maxTx}] y范围=[{minTy},{maxTy}] | " +
                            $"tiles_map={mapW}x{mapH}, 纹理={_w}x{_h}, scaleX={scaleX:F3}, scaleY={scaleY:F3}, " +
                            $"映射格数={mapped}, 大区数={Areas.Count}");
            }

            sw.Restart();

            // ★ 补洞：一次多源 BFS
            FloodFillHoles(idArea, _w, _h);
            float tFill = sw.ElapsedMilliseconds;
            sw.Restart();

            // ★ 湖泊归属：内陆水域按接壤大区分配
            int lakeAssigned = 0;
            HashSet<WorldTile> inland = GeoRegion.FindInlandWater(World.world.tiles_map, mapW, mapH);
            float tInland = sw.ElapsedMilliseconds;
            sw.Restart();

            GeoRegion.AssignLakes(Areas, idArea, _w, _h, World.world.tiles_map, mapW, mapH, inland, ref lakeAssigned);
            float tLake = sw.ElapsedMilliseconds;
            sw.Restart();
            ExtLog.Info($"GeoRegionMapPainter: 湖泊归属 {lakeAssigned} 格");

            // ★ 性能关键：每种大区的填充色/边界色预先算一次，
            //   否则每格都要调 FillColor/EdgeColor（内部有多次 Color32.Lerp 和属性访问）。
            int areaCount = Areas.Count;
            var fillColors = new Color32[areaCount + 1];
            var edgeColors = new Color32[areaCount + 1];
            for (int i = 0; i < areaCount; i++)
            {
                GeoRegion.Area a = Areas[i];
                if (a == null) continue;
                fillColors[i + 1] = FillColor(a);
                edgeColors[i + 1] = EdgeColor(a);
            }

            // 逐格判定：有邻居不同属 → 边缘色，否则填充色
            int painted = 0, edges = 0;
            for (int y = 0; y < _h; y++)
            {
                int rowBase = y * _w;
                for (int x = 0; x < _w; x++)
                {
                    int id = rowBase + x;
                    int owner = idArea[id];
                    if (owner == 0) continue;

                    bool edge = false;
                    // 左
                    if (x == 0) edge = true;
                    else if (idArea[id - 1] != owner) edge = true;
                    // 右
                    if (!edge)
                    {
                        if (x + 1 >= _w) edge = true;
                        else if (idArea[id + 1] != owner) edge = true;
                    }
                    // 上
                    if (!edge)
                    {
                        if (y == 0) edge = true;
                        else if (idArea[id - _w] != owner) edge = true;
                    }
                    // 下
                    if (!edge)
                    {
                        if (y + 1 >= _h) edge = true;
                        else if (idArea[id + _w] != owner) edge = true;
                    }

                    _buf[id] = edge ? edgeColors[owner] : fillColors[owner];
                    painted++;
                    if (edge) edges++;
                }
            }

            float tPaint = sw.ElapsedMilliseconds;
            sw.Restart();

            if (painted == 0)
            {
                ExtLog.Warn("GeoRegionMapPainter: 未绘制任何格子");
                return;
            }

            try
            {
                _tex.SetPixels32(_buf);
                _tex.Apply(false, false);
                Show();
                float tUpload = sw.ElapsedMilliseconds;

                ExtLog.Info($"GeoRegionMapPainter: 自绘 {painted} 格（边界 {edges}）| " +
                            $"耗时: 清空{tClear}ms 映射+补洞{tFill}ms 内陆{tInland}ms 湖泊{tLake}ms " +
                            $"上色{tPaint}ms 上传{tUpload}ms");

                // 显示大区名牌（复用游戏原生名牌预制体）
                try
                {
                    GeoRegionNameplates.Show(Areas);
                }
                catch (Exception ne)
                {
                    ExtLog.Warn("GeoRegionMapPainter: 名牌显示失败 " + ne.Message);
                }
            }
            catch (Exception e)
            {
                ExtLog.Warn("GeoRegionMapPainter: 纹理上传失败 " + e.Message);
            }
        }

        private static bool Differs(int[] pIdArea, int pX, int pY, int pOwner, int pW, int pH)
        {
            if (pX < 0 || pY < 0 || pX >= pW || pY >= pH) return true;   // 地图外算边界
            int id = pY * pW + pX;
            return pIdArea[id] != pOwner;
        }

        /// <summary>
        /// 填充大区内部的空洞。
        ///
        /// Area.tiles 只包含「可通行陆地」（非水、非高山）。
        /// 高山被 IsPassableLand 排除，导致大区内部出现大量透明空洞（视觉上像棉絮）。
        ///
        /// 算法：对每个无归属的**陆地**格子（非水），
        /// 取它四邻里出现最多的大区编号填入。
        /// 这样山地、丘陵会被周围平原的大区吸收，形成完整色块。
        /// </summary>
        /// <summary>
        /// 填充大区内部空洞（山地/丘陵/孤立块）。
        ///
        /// ═══ 性能教训 ═══
        /// 旧实现是「多轮全图扫描」：每轮扫 pW×pH 格，最多 200 轮。
        /// 320×320 地图 = 10 万格 × 45 轮 = 450 万次格检查，每次还要查 4 邻居，
        /// 实际约 2000 万次运算 —— 这就是卡顿和崩溃的元凶。
        ///
        /// ═══ 新实现：一次多源 BFS ═══
        /// 把所有「已有归属」的陆地格作为种子放入队列，
        /// 一次广度优先扩散，天然按距离由近及远填充所有空白陆地。
        /// 复杂度 O(n)，n = 地图格数。
        /// </summary>
        private static void FloodFillHoles(int[] pIdArea, int pW, int pH)
        {
            if (World.world == null || World.world.tiles_map == null) return;
            WorldTile[,] map = World.world.tiles_map;

            var queue = new Queue<int>(pW * pH / 8);
            int filled = 0;

            // 1. 所有已有归属的陆地格入队（多源）
            for (int y = 0; y < pH; y++)
            {
                for (int x = 0; x < pW; x++)
                {
                    int id = y * pW + x;
                    if (pIdArea[id] == 0) continue;

                    WorldTile t = map[x, y];
                    if (t == null || t.is_liquid) continue;
                    queue.Enqueue(id);
                }
            }

            int seedCount = queue.Count;
            if (seedCount == 0) return;

            // 2. 一次 BFS 扩散，按最近种子着色
            while (queue.Count > 0)
            {
                int id = queue.Dequeue();
                int cx = id % pW;
                int cy = id / pW;
                int owner = pIdArea[id];

                for (int k = 0; k < 4; k++)
                {
                    int nx = cx + (k == 0 ? -1 : k == 1 ? 1 : 0);
                    int ny = cy + (k == 2 ? -1 : k == 3 ? 1 : 0);
                    if (nx < 0 || ny < 0 || nx >= pW || ny >= pH) continue;

                    int nid = ny * pW + nx;
                    if (pIdArea[nid] != 0) continue;

                    WorldTile t = map[nx, ny];
                    if (t == null) continue;
                    if (t.is_liquid) continue;      // 水不填（湖泊另由 AssignLakes 处理）

                    pIdArea[nid] = owner;
                    filled++;
                    queue.Enqueue(nid);
                }
            }

            ExtLog.Info($"GeoRegionMapPainter: 补洞 {filled} 格（一次 BFS，种子 {seedCount}）");
        }


        /// <summary>诊断：统计 biome_id 与 biome_tags 的实际分布。</summary>
        private static void DiagnoseBiomes(int pW, int pH)
        {
            try
            {
                if (World.world == null || World.world.tiles_map == null) return;
                WorldTile[,] map = World.world.tiles_map;

                var ids = new Dictionary<string, int>();
                var tags = new Dictionary<string, int>();
                int noId = 0, noTag = 0, total = 0;

                for (int y = 0; y < pH; y++)
                {
                    for (int x = 0; x < pW; x++)
                    {
                        WorldTile t = map[x, y];
                        if (t == null) continue;
                        total++;

                        string bid = null;
                        try { bid = t.main_type.biome_id; } catch { }
                        if (string.IsNullOrEmpty(bid)) noId++;
                        else
                        {
                            if (!ids.ContainsKey(bid)) ids[bid] = 0;
                            ids[bid]++;
                        }

                        HashSet<BiomeTag> bt = null;
                        try { bt = t.main_type.biome_tags; } catch { }
                        if (bt == null || bt.Count == 0) noTag++;
                        else
                        {
                            foreach (BiomeTag tag in bt)
                            {
                                string k = tag.ToString();
                                if (!tags.ContainsKey(k)) tags[k] = 0;
                                tags[k]++;
                            }
                        }
                    }
                }

                var sb = new System.Text.StringBuilder();
                sb.Append($"biome诊断: 总格 {total}, 无biome_id {noId}, 无biome_tags {noTag} | id: ");
                int shown = 0;
                foreach (KeyValuePair<string, int> kv in ids)
                {
                    if (shown++ >= 14) { sb.Append("..."); break; }
                    sb.Append($"{kv.Key}={kv.Value} ");
                }
                sb.Append(" | tags: ");
                shown = 0;
                foreach (KeyValuePair<string, int> kv in tags)
                {
                    if (shown++ >= 10) { sb.Append("..."); break; }
                    sb.Append($"{kv.Key}={kv.Value} ");
                }
                ExtLog.Info("GeoRegionMapPainter: " + sb);
            }
            catch (Exception e)
            {
                ExtLog.Debug("DiagnoseBiomes: " + e.Message);
            }
        }

        private static int NeighborOwner(int[] pIdArea, int pX, int pY, int pW, int pH)
        {
            if (pX < 0 || pY < 0 || pX >= pW || pY >= pH) return 0;
            return pIdArea[pY * pW + pX];
        }

        /// <summary>诊断：统计水域构成，确认「湖泊」如何识别。</summary>
        private static void DiagnoseWater(int pW, int pH)
        {
            try
            {
                if (World.world == null || World.world.tiles_map == null) return;
                WorldTile[,] map = World.world.tiles_map;

                int liquid = 0, ocean = 0, notOcean = 0;
                var typeNames = new Dictionary<string, int>();

                for (int y = 0; y < pH; y++)
                {
                    for (int x = 0; x < pW; x++)
                    {
                        WorldTile t = map[x, y];
                        if (t == null) continue;
                        if (!t.is_liquid) continue;

                        liquid++;
                        string tn = "?";
                        try
                        {
                            tn = t.main_type.id ?? "?";
                            if (t.main_type.ocean) ocean++;
                            else notOcean++;
                        }
                        catch { }

                        if (!typeNames.ContainsKey(tn)) typeNames[tn] = 0;
                        typeNames[tn]++;
                    }
                }

                var sb = new System.Text.StringBuilder();
                sb.Append($"水域诊断: 总 liquid={liquid}, ocean标志=true {ocean}, false {notOcean}；类型: ");
                foreach (KeyValuePair<string, int> kv in typeNames) sb.Append($"{kv.Key}={kv.Value} ");
                ExtLog.Info("GeoRegionMapPainter: " + sb);
            }
            catch (Exception e)
            {
                ExtLog.Debug("DiagnoseWater: " + e.Message);
            }
        }

        private static Color32 ColorFor(GeoRegion.Area pArea)
        {
            Color c = pArea.mapColor;

            if (!pArea.enabled)
                c = new Color(c.r * 0.55f, c.g * 0.55f, c.b * 0.55f, 0.30f);
            else if (!pArea.qualifies)
            {
                float gray = (c.r + c.g + c.b) / 3f;
                c = new Color(
                    Mathf.Lerp(c.r, gray, 0.5f),
                    Mathf.Lerp(c.g, gray, 0.5f),
                    Mathf.Lerp(c.b, gray, 0.5f),
                    c.a * 0.7f);
            }

            if (Selected != null && ReferenceEquals(Selected, pArea))
                c = new Color(
                    Mathf.Min(1f, c.r * 1.2f + 0.3f),
                    Mathf.Min(1f, c.g * 1.2f + 0.3f),
                    Mathf.Min(1f, c.b * 1.2f + 0.3f),
                    0.85f);

            return new Color32(
                (byte)Mathf.Clamp(c.r * 255f, 0, 255),
                (byte)Mathf.Clamp(c.g * 255f, 0, 255),
                (byte)Mathf.Clamp(c.b * 255f, 0, 255),
                (byte)Mathf.Clamp(c.a * 255f, 0, 255));
        }

        // ═══════════ 原版风格配色（抄自 SB Borders.cs L318-L327）═══════════

        /// <summary>内部填充：不透明的高饱和底色（不再半透明发白）。</summary>
        private static Color32 FillColor(GeoRegion.Area pArea)
        {
            Color c = pArea.mapColor;

            if (!pArea.enabled)
            {
                // 未启用：压暗，但仍是实色
                return new Color32(
                    (byte)(c.r * 140f), (byte)(c.g * 140f), (byte)(c.b * 140f), 200);
            }

            if (!pArea.qualifies)
            {
                float gray = (c.r + c.g + c.b) / 3f;
                float m = 0.55f;
                return new Color32(
                    (byte)Mathf.Clamp(Mathf.Lerp(c.r, gray, m) * 235f, 0, 255),
                    (byte)Mathf.Clamp(Mathf.Lerp(c.g, gray, m) * 235f, 0, 255),
                    (byte)Mathf.Clamp(Mathf.Lerp(c.b, gray, m) * 235f, 0, 255),
                    215);
            }

            // 启用：提高到 ~78% 不透明，色块清晰
            return new Color32(
                (byte)Mathf.Clamp(c.r * 255f, 0, 255),
                (byte)Mathf.Clamp(c.g * 255f, 0, 255),
                (byte)Mathf.Clamp(c.b * 255f, 0, 255),
                200);
        }

        /// <summary>
        /// 边界色：原版是与「墨色」混合的深/浅描边，而不是提亮的同色。
        ///
        ///   tone    = 填充色
        ///   bright  = 亮度 >= 80
        ///   ink     = bright ? (16,23,29) : (235,233,214)   深墨 / 浅墨
        ///   edge    = Lerp(ink, tone, 0.10)                 几乎纯墨色
        ///   edge.a  = 不透明
        /// </summary>
        private static Color32 EdgeColor(GeoRegion.Area pArea)
        {
            Color32 tone = FillColor(pArea);

            if (Selected != null && ReferenceEquals(Selected, pArea))
                return new Color32(255, 250, 235, 255);   // 选中：亮白描边

            float lum = tone.r * 0.2126f + tone.g * 0.7152f + tone.b * 0.0722f;
            bool bright = lum >= 80f;

            Color32 ink = bright
                ? new Color32(16, 23, 29, 255)      // 深墨
                : new Color32(235, 233, 214, 255);  // 浅墨

            Color32 e = Color32.Lerp(ink, tone, 0.10f);
            e.a = 255;
            return e;
        }

        // ═══════════ 关闭其它地图图层 ═══════════

        private static readonly Dictionary<int, bool> _savedRenderers = new Dictionary<int, bool>();

        /// <summary>隐藏其它地图层，只留我们的自绘层。</summary>
        private static void HideOtherLayers()
        {
            try
            {
                MapBox map = World.world;
                if (map == null) return;

                List<MapLayer> layers = map._map_layers;
                if (layers == null) return;

                foreach (MapLayer l in layers)
                {
                    if (l == null || l.sprRnd == null) continue;
                    if (_go != null && l.gameObject == _go) continue;

                    int id = l.GetInstanceID();
                    if (!_savedRenderers.ContainsKey(id))
                        _savedRenderers[id] = l.sprRnd.enabled;

                    if (l.sprRnd.enabled) l.sprRnd.enabled = false;
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("HideOtherLayers: " + e.Message);
            }
        }

        /// <summary>恢复其它地图层。</summary>
        private static void RestoreOtherLayers()
        {
            try
            {
                MapBox map = World.world;
                if (map == null || map._map_layers == null) { _savedRenderers.Clear(); return; }

                foreach (MapLayer l in map._map_layers)
                {
                    if (l == null || l.sprRnd == null) continue;
                    int id = l.GetInstanceID();
                    bool was;
                    if (_savedRenderers.TryGetValue(id, out was))
                    {
                        if (l.sprRnd.enabled != was) l.sprRnd.enabled = was;
                    }
                }
                _savedRenderers.Clear();
            }
            catch { }
        }

        public static GeoRegion.Area AreaAtTile(int pX, int pY)
        {
            if (Areas == null) return null;
            foreach (GeoRegion.Area a in Areas)
            {
                if (a.isFragment || a.tiles == null) continue;
                for (int i = 0; i < a.tiles.Count; i++)
                {
                    WorldTile t = a.tiles[i];
                    if (t != null && t.x == pX && t.y == pY) return a;
                }
            }
            return null;
        }
    }
}
