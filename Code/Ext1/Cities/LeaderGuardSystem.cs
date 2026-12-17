using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ai.behaviours;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 异常城主 / 造船 / 营建防护（2026-12-18，223 年 NRE 风暴后补）。
    ///
    /// 现场（13:57 局）：
    ///   · `CityBehProduceBoat.execute` → `Docks.buildBoatFromHere` → `BuildingAsset.getBoatAssetIDFromType`
    ///     空引用 302 次（行 465/467/469 = getActorAsset() 或 architecture_asset 为空）；
    ///   · `CityBehBuild.execute` → `calcPossibleBuildings` 空引用 1 次
    ///     （`AssetManager.city_build_orders.get(actorAsset.build_order_template_id)` 取不到 → list 空引用）。
    /// 共因：该城城主 `ActorAsset` 缺 `architecture_asset` / `build_order_template_id` 不合法（非正常文明演员等），
    /// 原版造船/营建入口未判空 → 每年/每帧刷 NRE，最终把游戏拖死。
    ///
    /// 三道防线：
    ///   ① `City.setLeader` postfix：新城主资产不合格（缺 architecture 或 build_order）→ 立即 `removeLeader()`；
    ///   ② `CityBehProduceBoat.execute` prefix：资产缺 architecture → 跳过造船（记一次日志）；
    ///   ③ `CityBehBuild.execute` prefix：资产缺 architecture 或 build_order 取不到 → 跳过营建（记一次日志）。
    /// 注：这只是防御；根因（殖民地建国失败把城拆空 → 无主城）已在 ColonySystem 里修（只挑有开国资格的君主、失败不重试）。
    /// </summary>
    internal static class LeaderGuardSystem
    {
        public static bool Enabled = true;
        public static int RejectedLeaders, SkippedBoats, SkippedBuilds;
        private static readonly HashSet<long> _boatWarned = new HashSet<long>();
        private static readonly HashSet<long> _buildWarned = new HashSet<long>();
        private static readonly HashSet<long> _leaderWarned = new HashSet<long>();
        private static int _logCount;

        public static void Reset()
        {
            RejectedLeaders = SkippedBoats = SkippedBuilds = 0;
            _boatWarned.Clear();
            _buildWarned.Clear();
            _leaderWarned.Clear();
            _logCount = 0;
        }

        public static string Stat()
        {
            return $"异常城主撤换 {RejectedLeaders}、跳过造船 {SkippedBoats}、跳过营建 {SkippedBuilds}";
        }

        public static void Install(Harmony pHarmony)
        {
            if (!Enabled || pHarmony == null) return;
            try
            {
                MethodInfo mBoat = AccessTools.Method(typeof(ai.behaviours.CityBehProduceBoat), "execute", new[] { typeof(City) });
                if (mBoat != null)
                {
                    pHarmony.Patch(mBoat, prefix: new HarmonyMethod(typeof(LeaderGuardSystem), nameof(BoatPrefix)));
                    ExtLog.Info("LeaderGuard: 已挂 CityBehProduceBoat.execute（城主资产缺 architecture → 跳过造船，防 NRE）");
                }
                else ExtLog.Warn("LeaderGuard: 未找到 CityBehProduceBoat.execute");

                MethodInfo mBuild = AccessTools.Method(typeof(ai.behaviours.CityBehBuild), "execute", new[] { typeof(City) });
                if (mBuild != null)
                {
                    pHarmony.Patch(mBuild, prefix: new HarmonyMethod(typeof(LeaderGuardSystem), nameof(BuildPrefix)));
                    ExtLog.Info("LeaderGuard: 已挂 CityBehBuild.execute（城主资产/ build_order 非法 → 跳过营建，防 NRE）");
                }
                else ExtLog.Warn("LeaderGuard: 未找到 CityBehBuild.execute");

                MethodInfo mSet = AccessTools.Method(typeof(City), "setLeader", new[] { typeof(Actor), typeof(bool) });
                if (mSet != null)
                {
                    pHarmony.Patch(mSet, postfix: new HarmonyMethod(typeof(LeaderGuardSystem), nameof(AfterSetLeader)));
                    ExtLog.Info("LeaderGuard: 已挂 City.setLeader（城主资产不合格 → 撤换）");
                }
                else ExtLog.Warn("LeaderGuard: 未找到 City.setLeader");
            }
            catch (Exception e) { ExtLog.Warn("LeaderGuard: 挂载失败 " + e.Message); }
        }

        // ═══════════ 资产校验 ═══════════

        /// <summary>城主资产是否「可正常当城主」：getActorAsset 非空、有 architecture_asset、build_order 可取。</summary>
        private static bool AssetUsable(City pCity, out string pWhy)
        {
            pWhy = "";
            if (pCity == null) { pWhy = "city=null"; return false; }
            ActorAsset aa = null;
            try { aa = pCity.getActorAsset(); } catch { pWhy = "getActorAsset 异常"; return false; }
            if (aa == null) { pWhy = "getActorAsset=null"; return false; }
            if (aa.architecture_asset == null) { pWhy = "architecture_asset=null"; return false; }
            try
            {
                string tid = aa.build_order_template_id;
                if (string.IsNullOrEmpty(tid)) { pWhy = "build_order_template_id 空"; return false; }
                var lib = AssetManager.city_build_orders;
                if (lib == null) return true;
                if (lib.get(tid) == null) { pWhy = "build_order 缺失(" + tid + ")"; return false; }
            }
            catch { }
            return true;
        }

        // ═══════════ ① 换城主校验 ═══════════

        private static void AfterSetLeader(City __instance)
        {
            try
            {
                if (!Enabled || __instance == null || __instance.data == null) return;
                Actor ld = __instance.leader;
                if (ld == null || ld.data == null) return;
                string why;
                if (AssetUsable(__instance, out why)) return;

                RejectedLeaders++;
                long cid = 0; try { cid = __instance.getID(); } catch { }
                if (_leaderWarned.Add(cid) && _logCount < 30)
                {
                    _logCount++;
                    string aid = "asset=null";
                    try { if (ld.asset != null) aid = "asset=" + ld.asset.id; } catch { }
                    ExtLog.Warn($"LeaderGuard: [{__instance.name}] 城主 [{ld.name}] 资产不合资格（{aid}；{why}）→ 撤换（防造船/营建 NRE）");
                }
                try { __instance.removeLeader(); } catch { }
            }
            catch { }
        }

        // ═══════════ ② 造船入口 ═══════════

        private static bool BoatPrefix(City __0, ref BehResult __result)
        {
            try
            {
                if (!Enabled || __0 == null) return true;
                ActorAsset aa = null;
                try { aa = __0.getActorAsset(); } catch { aa = null; }
                if (aa != null && aa.architecture_asset != null) return true;   // 正常 → 原版

                SkippedBoats++;
                long cid = 0; try { cid = __0.getID(); } catch { }
                if (_boatWarned.Add(cid) && _logCount < 60)
                {
                    _logCount++;
                    ExtLog.Warn($"LeaderGuard: [{__0.name}] 造船跳过（{(aa == null ? "getActorAsset=null" : "architecture_asset=null（" + (aa.id ?? "?") + "）")}）");
                }
                __result = BehResult.Stop;
                return false;
            }
            catch { return true; }
        }

        // ═══════════ ③ 营建入口 ═══════════

        private static bool BuildPrefix(City __0, ref BehResult __result)
        {
            try
            {
                if (!Enabled || __0 == null) return true;
                string why;
                if (AssetUsable(__0, out why)) return true;                     // 正常 → 原版

                SkippedBuilds++;
                long cid = 0; try { cid = __0.getID(); } catch { }
                if (_buildWarned.Add(cid) && _logCount < 90)
                {
                    _logCount++;
                    ExtLog.Warn($"LeaderGuard: [{__0.name}] 营建跳过（{why}）");
                }
                __result = BehResult.Stop;
                return false;
            }
            catch { return true; }
        }
    }
}
