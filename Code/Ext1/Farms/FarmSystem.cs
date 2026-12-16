using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using ZongFaZhiExt.States;
using UnityEngine;

namespace ZongFaZhiExt.Farms
{
    /// <summary>
    /// 需求14：无风车耕地的 Harmony 挂载层。
    ///
    /// ═══ 两个补丁 ═══
    ///
    /// ① `CityBehCheckFarms.check(City)` 的 Postfix
    ///    把我们的耕地塞进 `city.calculated_farm_fields`。
    ///    `WorldBehaviourActions.updateFarmDecay` 靠这个白名单判断耕地是否合法——
    ///    不在里面的「带小麦建筑的耕地」会被摧毁并退化。
    ///
    /// ② `Wheat.update(float)` 的 Prefix
    ///    把时间增量减半 → 作物生长速度减半。
    ///
    /// ═══ 为什么用运行时反射找类型 ═══
    ///
    /// 和本项目其它补丁保持一致：游戏类型若签名变动，静默降级而不是崩整个模组。
    /// ═══
    /// </summary>
    internal static class FarmSystem
    {
        private static bool _patched;

        /// <summary>作物生长速度倍率（0.5 = 减半；2026-12-16 用户定「再减半」→ 0.25）。</summary>
        public const float GROWTH_MULTIPLIER = 0.25f;

        public static bool Enabled = true;

        // 诊断
        public static int CheckCalls, GrowthTicks;

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ── ① 白名单补给 ──
            try
            {
                Type t = FindGameType("CityBehCheckFarms");
                if (t == null) ExtLog.Warn("FarmSystem: 未找到 CityBehCheckFarms");
                else
                {
                    MethodInfo m = t.GetMethod("check",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                    if (m == null) ExtLog.Warn("FarmSystem: 未找到 CityBehCheckFarms.check");
                    else
                    {
                        pHarmony.Patch(m,
                            postfix: new HarmonyMethod(typeof(FarmSystem), nameof(CheckPostfix)));
                        ExtLog.Info("FarmSystem: 已挂 CityBehCheckFarms.check（耕地白名单补给）");
                    }
                }
            }
            catch (Exception e) { ExtLog.Warn("FarmSystem: check 挂载失败 " + e.Message); }

            // ── ② 作物生长减半 ──
            try
            {
                Type t = FindGameType("Wheat");
                if (t == null) ExtLog.Warn("FarmSystem: 未找到 Wheat");
                else
                {
                    MethodInfo m = t.GetMethod("update",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, new[] { typeof(float) }, null);

                    if (m == null) ExtLog.Warn("FarmSystem: 未找到 Wheat.update(float)");
                    else
                    {
                        pHarmony.Patch(m,
                            prefix: new HarmonyMethod(typeof(FarmSystem), nameof(GrowthPrefix)));
                        ExtLog.Info($"FarmSystem: 已挂 Wheat.update（生长 ×{GROWTH_MULTIPLIER}）");
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Warn("FarmSystem: update 挂载失败 " + e.Message);

                // 兜底：直接改小麦资源 growth_time（×2 → 生长减半）
                TrySlowGrowthByAsset();
            }

            // ── ③ 农夫门槛：没有风车也要分配农夫 ──
            try
            {
                Type t = FindGameType("CityBehCheckCitizenTasks");
                if (t == null) ExtLog.Warn("FarmSystem: 未找到 CityBehCheckCitizenTasks");
                else
                {
                    MethodInfo m = t.GetMethod("execute",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                    if (m == null) ExtLog.Warn("FarmSystem: 未找到 CityBehCheckCitizenTasks.execute");
                    else
                    {
                        pHarmony.Patch(m,
                            transpiler: new HarmonyMethod(typeof(FarmSystem), nameof(CitizenTasksTranspiler)));
                        ExtLog.Info("FarmSystem: 已挂 CityBehCheckCitizenTasks.execute（无风车也分配农夫）");
                    }
                }
            }
            catch (Exception e) { ExtLog.Warn("FarmSystem: execute 挂载失败 " + e.Message); }

            // ── ④ 游牧国家禁止建风车（需求15 / B2）──
            try
            {
                Type t = FindGameType("CityBehBuild");
                if (t == null) ExtLog.Warn("FarmSystem: 未找到 CityBehBuild");
                else
                {
                    MethodInfo m = t.GetMethod("canUseBuildAsset",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                    if (m == null) ExtLog.Warn("FarmSystem: 未找到 CityBehBuild.canUseBuildAsset");
                    else
                    {
                        pHarmony.Patch(m,
                            prefix: new HarmonyMethod(typeof(FarmSystem), nameof(WindmillBlockPrefix)));
                        ExtLog.Info("FarmSystem: 已挂 CityBehBuild.canUseBuildAsset（游牧禁建风车）");
                    }
                }
            }
            catch (Exception e) { ExtLog.Warn("FarmSystem: 风车禁令挂载失败 " + e.Message); }

            _patched = true;
        }

        /// <summary>
        /// 游牧国家禁止建风车（B2）。
        ///
        /// `CityBehBuild.calcPossibleBuildings` 会遍历建造订单，逐个问
        /// `canUseBuildAsset(order, city)`。这里直接否决风车的订单，
        /// 游牧城市就不会建风车了。
        /// </summary>
        private static bool WindmillBlockPrefix(BuildOrder __0, City __1, ref bool __result)
        {
            if (!Enabled) return true;

            try
            {
                if (__0 == null || __1 == null) return true;
                StateKind cityKind = StateKindSystem.ProductionKind(__1);
                if (cityKind != StateKind.Nomadic && cityKind != StateKind.Commercial
                    && cityKind != StateKind.Stronghold) return true;

                BuildingAsset asset = __0.getBuildingAsset(__1, null);
                if (asset == null) return true;

                // 风车：游牧 / 商业 / 据点 都禁建
                if (asset.type == "type_windmill")
                {
                    __result = false;
                    return false;
                }

                // 市场：据点禁建（需求22）
                if (cityKind == StateKind.Stronghold && asset.type == "type_market")
                {
                    __result = false;
                    return false;
                }
            }
            catch { }

            return true;
        }

        /// <summary>
        /// 把 `city.hasBuildingType("type_windmill", ...)` 的调用换成
        /// `HasWindmillOrFarm(city, type, ...)`：
        ///   有风车 → 原样返回 true
        ///   没风车但我们在这座城造了田 → 也返回 true
        ///
        /// 只改这一处调用点，不影响建造 AI 对风车的判断。
        /// </summary>
        private static IEnumerable<CodeInstruction> CitizenTasksTranspiler(
            IEnumerable<CodeInstruction> pInstructions)
        {
            var list = new List<CodeInstruction>(pInstructions);

            try
            {
                MethodInfo helper = typeof(FarmSystem).GetMethod(nameof(HasWindmillOrFarm),
                    BindingFlags.Public | BindingFlags.Static);
                if (helper == null) return list;

                int patched = 0;

                for (int i = 0; i < list.Count; i++)
                {
                    CodeInstruction ci = list[i];
                    if (ci.opcode != OpCodes.Callvirt) continue;

                    MethodInfo mi = ci.operand as MethodInfo;
                    if (mi == null || mi.Name != "hasBuildingType") continue;

                    // 往前几条里必须出现 ldstr "type_windmill"
                    bool windmill = false;
                    for (int j = i - 1; j >= Math.Max(0, i - 4); j--)
                    {
                        if (list[j].opcode == OpCodes.Ldstr
                            && (list[j].operand as string) == "type_windmill")
                        {
                            windmill = true;
                            break;
                        }
                    }

                    if (!windmill) continue;

                    list[i] = new CodeInstruction(OpCodes.Call, helper)
                    {
                        labels = ci.labels,
                        blocks = ci.blocks
                    };
                    patched++;
                }

                if (patched > 0)
                    ExtLog.Info($"FarmSystem: transpiler 替换了 {patched} 处风车判定");
            }
            catch (Exception e)
            {
                ExtLog.Debug("FarmSystem.CitizenTasksTranspiler: " + e.Message);
            }

            return list;
        }

        /// <summary>原 hasBuildingType 的替身：有风车，或本城有我们造的田。</summary>
        public static bool HasWindmillOrFarm(City pCity, string pType, bool pFlag, TileIsland pIsland)
        {
            try
            {
                if (pCity == null) return false;

                if (pCity.hasBuildingType(pType, pFlag, pIsland)) return true;

                return pType == "type_windmill" && FarmPlotPlanner.HasFarm(pCity);
            }
            catch { return false; }
        }

        // ═══════════ ① 白名单 ═══════════

        private static void CheckPostfix(City __0)
        {
            if (!Enabled) return;

            try
            {
                if (__0 == null || __0.data == null) return;
                CheckCalls++;
                FarmPlotPlanner.FeedWhitelist(__0);

                // 游牧：清空原版扩张池，防止风车农夫继续把田扩到 1/50 以上。
                // （原版农夫只会从 calculated_place_for_farms 里选点，
                //   我们从不给它喂这个池，清掉后原版扩张就彻底停了）
                try
                {
                    StateKind cityKind = StateKindSystem.ProductionKind(__0);
                    if (cityKind == StateKind.Nomadic || cityKind == StateKind.Commercial
                        || cityKind == StateKind.Stronghold)
                    {
                        WorldTileContainer place = __0.calculated_place_for_farms;
                        if (place != null) place.Clear();
                    }
                }
                catch { }
            }
            catch (Exception e)
            {
                ExtLog.Debug("FarmSystem.CheckPostfix: " + e.Message);
            }
        }

        // ═══════════ ② 生长减半 ═══════════

        /// <summary>
        /// Wheat.update(float pDeltaTime) 里累加 grow_time。
        /// 把 deltaTime 减半即等价于生长速度减半。
        /// </summary>
        private static void GrowthPrefix(ref float __0)
        {
            if (!Enabled) return;

            try
            {
                // 实例方法：__instance 是 this，第一个参数是 __0（不是 __1）
                __0 *= GROWTH_MULTIPLIER;
                GrowthTicks++;
            }
            catch { }
        }

        /// <summary>
        /// 生长减半的兜底方案：把小麦建筑资源的 growth_time 翻倍。
        ///
        /// Wheat.update 的判断是 `grow_time >= asset.growth_time * (level+1)`，
        /// 把 growth_time 翻倍等价于生长速度减半，无需改 IL。
        /// </summary>
        private static void TrySlowGrowthByAsset()
        {
            try
            {
                Type tMgr = FindGameType("AssetManager");
                if (tMgr == null) { ExtLog.Warn("FarmSystem: 兜底失败，未找到 AssetManager"); return; }

                FieldInfo fi = tMgr.GetField("buildings",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object lib = fi != null ? fi.GetValue(null) : null;
                if (lib == null) return;

                MethodInfo get = lib.GetType().GetMethod("get", new[] { typeof(string) });
                if (get == null) return;

                object asset = get.Invoke(lib, new object[] { "wheat" });
                if (asset == null) { ExtLog.Warn("FarmSystem: 兜底失败，未找到 wheat 资源"); return; }

                FieldInfo fiGrow = asset.GetType().GetField("growth_time",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (fiGrow != null && fiGrow.FieldType == typeof(float))
                {
                    float v = (float)fiGrow.GetValue(asset);
                    fiGrow.SetValue(asset, v * 4f);   // 0.25 倍生长 = growth_time ×4
                    ExtLog.Info($"FarmSystem: 兜底生效 —— wheat.growth_time {v} → {v * 4f}");
                }
                else ExtLog.Warn("FarmSystem: 兜底失败，growth_time 字段不可用");
            }
            catch (Exception e)
            {
                ExtLog.Warn("FarmSystem: 兜底异常 " + e.Message);
            }
        }

        // ═══════════ 工具 ═══════════

        internal static Type FindGameType(string pName)
        {
            try
            {
                Type t = typeof(City).Assembly.GetType(pName, false);
                if (t != null) return t;

                Assembly[] all = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < all.Length; i++)
                {
                    try
                    {
                        t = all[i].GetType(pName, false);
                        if (t != null) return t;
                    }
                    catch { }
                }

                // 短名兜底：遍历所有类型按 Name 匹配。
                // 游戏里一堆行为类在 ai.behaviours 命名空间下，
                // 只传类名是找不到的（CityBehCheckCitizenTasks、BehFindWheat 都是）。
                for (int i = 0; i < all.Length; i++)
                {
                    try
                    {
                        Type[] types = all[i].GetTypes();
                        for (int j = 0; j < types.Length; j++)
                        {
                            if (types[j].Name == pName) return types[j];
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        public static void Reset()
        {
            CheckCalls = GrowthTicks = 0;
            FarmPlotPlanner.Reset();
        }

        public static string Stat()
        {
            return FarmPlotPlanner.Stat() + $"；白名单补给 {CheckCalls} 次，生长tick {GrowthTicks}";
        }
    }
}
