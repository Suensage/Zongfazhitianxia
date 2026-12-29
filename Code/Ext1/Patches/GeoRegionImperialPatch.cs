using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 需求1：地理大区称帝判定。
    ///
    /// 原逻辑：本国全图陆地/人口 对比 全图陆地/人口（40% / 50%）。
    /// 目标：  本国在「首都所在地理大区」的陆地/人口 对比 该大区的陆地/人口（仍是 40% / 50%）。
    ///
    /// 实现方式（最小侵入）：
    ///   用 Postfix 观察 Eligible 的返回值。
    ///   - 原方法返回 true  → 维持 true（原口径已达标，必然也达标）
    ///   - 原方法返回 false → 用大区口径重新判定，不通过则仍为 false
    ///
    /// 这样完全不碰 out 参数，也不短路原方法体，风险最低。
    ///
    /// 关于 out CountryRecord：Prefix/Postfix 都不写它，原方法自己会赋值。
    /// </summary>
    internal static class GeoRegionImperialPatch
    {
        private static bool _patched;

        private static int _cacheYear = int.MinValue;
        private static int _cacheWorldLand;
        private static List<GeoRegion.Area> _cacheAreas;

        // 诊断
        public static int Seen, Upgraded, Rejected;

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            Type sys = ZfzBridge.FindType("Chinese_Name.lineage.ImperialSystem");
            if (sys == null)
            {
                ExtLog.Warn("GeoRegionImperial: 未找到 ImperialSystem，需求1 未启用");
                return;
            }

            MethodInfo target = ZfzBridge.FindMethod(sys, "Eligible", 5);
            if (target == null)
            {
                ExtLog.Warn("GeoRegionImperial: 未找到 Eligible，需求1 未启用");
                return;
            }

            try
            {
                pHarmony.Patch(target,
                    postfix: new HarmonyMethod(typeof(GeoRegionImperialPatch), nameof(Postfix)));
                _patched = true;
                ExtLog.Info("GeoRegionImperial: 已挂载 ImperialSystem.Eligible (postfix)");
            }
            catch (Exception e)
            {
                ExtLog.Warn("GeoRegionImperial: 挂载失败 " + e.Message);
            }
        }

        /// <summary>
        /// 后缀。只在"原判定为 false"时尝试用大区口径翻案。
        /// </summary>
        /// <summary>
        /// 后缀。只在"原判定为 false"时尝试用大区口径翻案。
        ///
        /// ★ 必须与目标方法签名对齐：
        ///   Eligible(Kingdom pKingdom, int pYear, int pWorldLand, int pWorldPop,
        ///            ref CountryRecord pRecord) → bool
        /// 参数少写（之前只写 2 个）会被 Harmony 判为不匹配，补丁静默失效。
        /// </summary>
        private static void Postfix(Kingdom __0, int __1, int __2, int __3,
                                    ref bool __result)
        {
            try
            {
            Kingdom kingdom = __0;
            int year = __1;
            if (kingdom == null) return;
            // 2026-12-28：殖民地不是独立国体，流寇无合法国家资格；原判定与大区翻案都不得给它们称帝资格。
            if (Chinese_Name.lineage.ImperialSystem.IsImperialIneligibleKind(kingdom))
            {
                __result = false;
                return;
            }

                // ★ 已经是皇帝的国家一律不能当候选。
                //
                // ImperialSystem.Annual 的循环是「找到一个合格的就 Claim 并 break」，
                // 每年只认一个。若已称帝的国家被判为合格，循环每年都停在它身上，
                // 其它大区的国家永远轮不到。
                //
                // 注意两点：
                //   ① MultiEmperorSystem 在 Annual 期间会把「非首位」皇帝临时降为 0，
                //      所以不能只看 regime，要连 KnownEmperorIds 一起查。
                //   ② 必须把 __result 强制置 false——原来的实现只 return，
                //      若原判定本来就是 true，循环照样会挑中它。
                try
                {
                    bool isKnownEmperor = MultiEmperorSystem.KnownEmperorIds.Contains(kingdom.getID());
                    if (!isKnownEmperor)
                    {
                        object rec0 = ImperialBridge.GetRecord(kingdom.getID());
                        if (rec0 != null && ImperialBridge.GetRegime(rec0) == 1) isKnownEmperor = true;
                    }

                    if (isKnownEmperor)
                    {
                        __result = false;
                        return;
                    }
                }
                catch { }

                if (__result) return; // 原判定已达标

                Seen++;

                // 无法判定（数据缺失等）→ 原结论保持不变，但把原因记下来
                if (!TryRegionJudge(kingdom, year, out bool pOk, out string pWhy))
                {
                    if (Seen <= 10 || Seen % 100 == 0)
                        ExtLog.Info($"GeoRegionImperial: 无法判定 #{Seen} {kingdom.name}: {pWhy}");
                    return;
                }

                if (pOk)
                {
                    __result = true;
                    Upgraded++;

                    // 原版随后会用 Eligible 的 out 参数去调 Claim。
                    // 那条路径可能拿到 null record 而空转，所以这里主动补一次。
                    try
                    {
                        object rec = ImperialBridge.GetRecord(kingdom.getID());
                        if (rec != null && ImperialBridge.GetRegime(rec) == 0)
                        {
                            if (ImperialBridge.InvokeClaim(kingdom, rec, year))
                                ExtLog.Info($"GeoRegionImperial: 主动称帝 {kingdom.name}（年{year}）");
                        }
                    }
                    catch (Exception ie) { ExtLog.Debug("主动称帝失败: " + ie.Message); }

                    ExtLog.Info($"GeoRegionImperial: 按大区口径放行称帝 ({pWhy})");
                }
                else
                {
                    Rejected++;
                    // 前 10 次 + 之后每 50 次打印一次，看清卡在哪
                    if (Rejected <= 10 || Rejected % 50 == 0)
                        ExtLog.Info($"GeoRegionImperial: 未达标（#{Rejected}）{kingdom.name}: {pWhy}");
                }
            }
            catch (Exception e)
            {
                ExtLog.Warn("GeoRegionImperial.Postfix 异常（结果保持原样）: " + e.Message);
            }
        }

        /// <summary>
        /// 用大区口径判定。返回 false 表示"无法判定"（交还原结论）。
        /// </summary>
        private static bool TryRegionJudge(Kingdom pKingdom, int pYear, out bool pOk, out string pWhy)
        {
            pOk = false;
            pWhy = null;

            if (Chinese_Name.lineage.ImperialSystem.IsImperialIneligibleKind(pKingdom))
            {
                pWhy = Chinese_Name.lineage.ImperialSystem.ImperialIneligibleKind(pKingdom) == "colony"
                    ? "殖民地不得称帝" : "流寇不得称帝";
                return true; // 能判定，结论是不合格
            }

            // 2026-12-29：只替代全图比例，不翻案其他硬门槛。上局同区重复者被真废黜并设20年冷却，
            // 原Eligible正确因冷却拒绝，但此处未查冷却又用大区口径放行，毅朝341被撤、346又复称。
            // 这里直接复用ImperialSystem同一硬门槛；冷却/摄理/幼主/正统战中等不得靠地方比例绕过。
            Chinese_Name.debug.CountryRecord hardRecord;
            if (!Chinese_Name.lineage.ImperialSystem.PassesImperialHardGates(pKingdom, pYear, out hardRecord))
            {
                pWhy = "原版硬门槛未满足（无合法国王/摄理未结/已有帝位/正统战中/再称帝冷却）";
                return true; // 能判定，结论是不合格
            }

            // ═══ 先复刻原版的硬门槛 ═══
            //
            // 我们的补丁挂在 ImperialSystem.Eligible 上，只在原判定为 false 时翻案。
            // 但原判定可能因为「年限不足」而 false——那种情况不该由大区口径救回来，
            // 否则等于绕过 IMPERIAL_MIN_YEAR（默认 100 年）。
            //
            // 所以这里先自查一遍年限，不足就直接交还原结论。
            int minYear = (int)ZfzBridge.ReadRuleFloat("IMPERIAL_MIN_YEAR", 100f);
            if (pYear < minYear)
            {
                pWhy = $"年 {pYear} < {minYear}（IMPERIAL_MIN_YEAR），尚不可称帝";
                return false;
            }

            // 首都
            City capital;
            try { capital = pKingdom.capital; } catch { return false; }
            if (capital == null) { pWhy = "无首都"; return false; }

            WorldTile capTile;
            try { capTile = capital.getTile(); } catch { return false; }
            if (capTile == null) { pWhy = "首都没格子"; return false; }

            // 大区（按年缓存）
            int worldLand = GeoRegion.WorldLand();
            if (worldLand <= 0) { pWhy = "全图陆地不可考"; return false; }

            if (_cacheAreas == null || _cacheWorldLand != worldLand || _cacheYear != pYear)
            {
                _cacheAreas = GeoRegion.GetShared(worldLand);
                _cacheWorldLand = worldLand;
                _cacheYear = pYear;

                // 每次重算时输出全部大区概况，便于验证划分效果
                int q = 0;
                var sb = new System.Text.StringBuilder();
                sb.Append($"GeoRegionImperial: 年{pYear} 全图陆地 {worldLand}，共 {_cacheAreas.Count} 块：");
                foreach (GeoRegion.Area a in _cacheAreas)
                {
                    if (a.qualifies) q++;
                    sb.Append($" [{a.name} {a.land}格{(a.qualifies ? "√" : "×")}]");
                }
                sb.Append($" 合格 {q} 个");
                ExtLog.Info(sb.ToString());
            }
            if (_cacheAreas == null || _cacheAreas.Count == 0) { pWhy = "无可划分大区"; return false; }

            GeoRegion.Area area = GeoRegion.FindAreaOf(_cacheAreas, capTile);
            if (area == null) { pWhy = "首都不在任何大区"; return false; }

            // 首都落在碎片上：
            //   · 已并入大区 → 用所属大区的口径（大片的一部分）
            //   · 未并入（距离 >10 的孤岛）→ 永远无法称帝
            if (area.isFragment)
            {
                if (area.owner != null)
                {
                    GeoRegion.Area host = area.owner;
                    pWhy = $"首都位于碎片，归属大区 [{host.name}]";
                    area = host;
                }
                else
                {
                    pWhy = $"首都位于孤岛（距最近大区 {area.annexDistance} 格 > {GeoRegion.ANNEX_MAX_CHEBYSHEV}），无法称帝";
                    return true;   // 能判定，结论是不合格
                }
            }

            if (!area.qualifies) { pWhy = $"首都所在大区 [{area.name}] 面积 {area.land} 不足（需 ≥{GeoRegion.MIN_AREA_ABS} 或 ≥全图 1/15）"; return false; }

            // 「未启用」原判据是 buildable && kingdomCount>0。
            // 但 buildable 要求可建城地块 ≥5%，山地/荒漠多的大区会误判为不可建城，
            // 哪怕区里明明已经有城。称帝只看「区内有没有国家」，用 kingdomCount 就够。
            if (area.kingdomCount <= 0 && !area.enabled)
            {
                pWhy = $"首都所在大区 [{area.name}] 区内无国家（kingdomCount=0, buildable={area.buildable}）";
                return false;
            }

            int areaLand = area.land;
            int realmLand = GeoRegion.RealmLandInArea(pKingdom, area);
            int areaPop = GeoRegion.AreaSapientPopulation(area);
            int realmPop = GeoRegion.RealmPopulationInArea(pKingdom, area);

            if (areaLand <= 0) { pWhy = $"大区 [{area.name}] 面积不可考"; return false; }

            float landRatio = ZfzBridge.ReadRuleFloat("IMPERIAL_LAND_RATIO", 0.40f);
            float popRatio = ZfzBridge.ReadRuleFloat("IMPERIAL_POP_RATIO", 0.50f);

            bool landOk = realmLand >= areaLand * landRatio;

            // 人口拿不到（区内城市没统计到）→ 只按陆地判，不因为算不出人口就否决
            bool popOk;
            if (areaPop <= 0)
                popOk = true;
            else
                popOk = realmPop >= areaPop * popRatio;

            pOk = landOk && popOk;
            pWhy = $"[{area.name}] 城{area.cityCount}/国{area.kingdomCount} " +
                   $"陆地 {realmLand}/{areaLand}({(areaLand > 0 ? realmLand * 100 / areaLand : 0)}%) " +
                   $"人口 {realmPop}/{areaPop}{(areaPop > 0 ? $"({realmPop * 100 / areaPop}%)" : "(无数据)")} " +
                   $"门槛 {landRatio:P0}/{popRatio:P0}";
            return true;
        }



        public static void ResetCache()
        {
            _cacheAreas = null;
            _cacheWorldLand = 0;
            _cacheYear = int.MinValue;
            _diagDone = false;
        }

        // ═══════════ 诊断：世界加载后输出一次完整划分报告 ═══════════

        private static bool _diagDone;
        private static int _diagTick;
        private static object _lastWorld;

        /// <summary>
        /// 由 ModClass 每帧驱动。世界就绪后输出一次大区划分全貌，
        /// 包括所有不合格的小碎片，便于调参。
        /// </summary>
        public static void TickDiagnostic()
        {
            if (_diagDone) return;
            try
            {
                _diagTick++;
                if (_diagTick % 30 != 0) return;

                if (World.world == null || World.world.zone_calculator == null) return;

                // 换世界了就重新诊断
                if (!ReferenceEquals(_lastWorld, World.world))
                {
                    _lastWorld = World.world;
                    _diagDone = false;
                }

                int year = Date.getCurrentYear();
                int worldLand = GeoRegion.WorldLand();
                if (worldLand <= 0) return;

                List<GeoRegion.Area> areas = GeoRegion.GetShared(worldLand);
                if (areas == null || areas.Count == 0) return;

                _diagDone = true;

                int qualified = 0;
                int annexed = 0, annexedLand = 0;
                int lone = 0, loneLand = 0;
                float minRatio = GeoRegion.MIN_AREA_RATIO;

                var bigSb = new System.Text.StringBuilder();
                var loneSb = new System.Text.StringBuilder();

                foreach (GeoRegion.Area a in areas)
                {
                    if (a.isFragment)
                    {
                        if (a.owner != null)
                        {
                            annexed++;
                            annexedLand += a.land;
                        }
                        else
                        {
                            lone++;
                            loneLand += a.land;
                            if (lone <= 15)
                                loneSb.Append($" [{a.land}格,距{a.annexDistance}]");
                        }
                        continue;
                    }

                    if (a.qualifies) qualified++;
                    string line = $"{a.name}({a.land}格,{a.land * 100f / worldLand:F1}%" +
                                  (a.annexedLand > 0 ? $"+并{a.annexed.Count}块{a.annexedLand}" : "") +
                                  (a.qualifies ? ")" : "×)");
                    bigSb.Append(' ').Append(line);
                }

                ExtLog.Info("════════ 地理大区划分报告 ════════");
                ExtLog.Info($"全图陆地 {worldLand} 格 · 门槛 {minRatio:P1}（{worldLand * minRatio:F0} 格）· 并入距离上限 {GeoRegion.ANNEX_MAX_CHEBYSHEV}");
                ExtLog.Info($"主体 {areas.Count - annexed - lone} 块（合格 {qualified}），已并入碎片 {annexed} 块（{annexedLand} 格），孤岛 {lone} 块（{loneLand} 格）");
                ExtLog.Info($"[主体]{bigSb}");
                if (lone > 0)
                {
                    ExtLog.Info($"[孤岛 · 无法称帝 · 共 {lone} 块 {loneLand} 格 = {loneLand * 100f / worldLand:F1}%]:{loneSb}");
                }
                ExtLog.Info("═════════════════════════════════");
            }
            catch (Exception e)
            {
                ExtLog.Warn("GeoRegion 诊断异常: " + e.Message);
            }
        }
    }
}
