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

        // ── 2026-12-18 二期：相对现在再降产 ──
        //   · 小麦：现在 ×0.25 → 0.125（周期再 ×2，vanilla ×8）
        //   · 9 种经济作物：现在 ×0.25 → 0.0625（周期再 ×4，vanilla ×16）
        //   · 其它 Wheat 组件植物（果丛等非经济作物）：保持 0.25
        public const float WHEAT_GROWTH_MULTIPLIER = 0.125f;
        public const float ECON_GROWTH_MULTIPLIER = 0.0625f;
        public static readonly string[] EconCropIds =
        {
            "crystal_plant", "fruit_bush", "candy_plant", "desert_plant", "snow_plant",
            "corrupted_plant", "flame_flower", "green_herb", "mushroom_red"
        };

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
                        { ExtLog.Info($"FarmSystem: 已挂 Wheat.update（小麦 ×{WHEAT_GROWTH_MULTIPLIER}；经济作物 ×{ECON_GROWTH_MULTIPLIER}；其它 ×{GROWTH_MULTIPLIER}）"); LogGrowthDiag(); }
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

            // ── ⑤ 经济田（每 4 块田 1 块种非麦作物；采集工种植；每株 2 产物、每次收获 1/5 重种）──
            try { EconFarmSystem.Install(pHarmony); }
            catch (Exception e) { ExtLog.Warn("FarmSystem: 经济田挂载失败 " + e.Message); }

            _patched = true;
        }

        /// <summary>
        /// 游牧国家禁止建风车（B2）。
        ///
        /// `CityBehBuild.calcPossibleBuildings` 会遍历建造订单，逐个问
        /// `canUseBuildAsset(order, city)`。这里直接否决风车的订单，
        /// 游牧城市就不会建风车了。
        /// </summary>
        private static bool _windmillCapLogged, _dockCapLogged;

        /// <summary>2026-12-19：数城里现有的某 type 建筑（直接遍历 city.buildings，不走可能过期的 buildings_dict_type 缓存）。
        /// 2026-12-20：只数「活着、不在移除中、不是废墟」的 —— 被拆成废墟的旧码头/风车不再占上限
        ///   （此前废墟仍算 → 上限永远卡住：码头升不了级 → 没有运输船 → 不向别的岛扩张）。</summary>
        private static int CityBuildingsOfType(City pCity, string pType)
        {
            int n = 0;
            try
            {
                var bs = pCity.buildings;
                if (bs == null) return 0;
                for (int i = 0; i < bs.Count; i++)
                {
                    Building b = bs[i];
                    if (b == null || b.asset == null || b.data == null) continue;
                    if (b.asset.type != pType) continue;
                    bool dead = false;
                    try { dead = b.isRuin() || b.isOnRemove() || b.isRemoved(); } catch { }
                    if (dead) continue;
                    n++;
                }
            }
            catch { }
            return n;
        }

        private static bool WindmillBlockPrefix(BuildOrder __0, City __1, ref bool __result)
        {
            if (!Enabled) return true;

            try
            {
                if (__0 == null || __1 == null) return true;
                BuildingAsset asset = __0.getBuildingAsset(__1, null);
                if (asset == null) return true;

                // 2026-12-19 用户定：一城只建 1 座风车。 （原版 limit_type 风车=1 没拦住多建）
                // ★ 2026-12-20 报错修：**升级订单（upgrade=true）不占「新建」名额** —— 此前一刀切把
                //   `order_windmill_0` 的升级单也拦了 → 风车升不到 windmill_human_1。
                // ★ 2026-12-20 15:2x 用户定：**码头数量限制放开**（此前一城 1 码头 → 升级单被拦 / 清存量
                //   年年拆码头 → 码头少、transport 船造不出来 → 不向远岛扩张）。码头完全交回原版 limit_type=5。
                bool isUpgrade = false;
                try { isUpgrade = __0.upgrade; } catch { }
                if (!isUpgrade)
                {
                    if (asset.type == "type_windmill" && CityBuildingsOfType(__1, "type_windmill") >= 1)
                    {
                        if (!_windmillCapLogged) { _windmillCapLogged = true; ExtLog.Info("BuildCap: 风车一城上限 1 —— 已有风车，否决再建"); }
                        __result = false;
                        return false;
                    }
                }

                StateKind cityKind = StateKindSystem.ProductionKind(__1);
                if (cityKind != StateKind.Nomadic && cityKind != StateKind.Commercial
                    && cityKind != StateKind.Stronghold) return true;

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

                // 所有城市都不让原版农夫再扩田：
                //   原版 behFindTileForFarm 把「带野植被的格」也当可扩点（canRemoveForFarms=flora），
                //   BehMakeFarm 直接在植被上铺耕地 → 田里长野草/野果；
                //   原版风车扩出来的麦田还会被我们矩形田吸收/改经济田 → 反复「清麦」。
                //   田全部由 FarmPlotPlanner 自己规划（已有田在 Rebuild 时接管）。
                try
                {
                    WorldTileContainer place = __0.calculated_place_for_farms;
                    if (place != null) place.Clear();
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
        /// <summary>按作物资产给生长倍率：wheat→WHEAT_GROWTH_MULTIPLIER；9 种经济作物→ECON_GROWTH_MULTIPLIER；其它→GROWTH_MULTIPLIER。</summary>
        private static float GrowthMultFor(Wheat pWheat)
        {
            try
            {
                Building b = pWheat != null ? pWheat.building : null;
                string id = (b != null && b.asset != null) ? b.asset.id : null;
                if (id == "wheat") return WHEAT_GROWTH_MULTIPLIER;
                if (!string.IsNullOrEmpty(id))
                {
                    for (int i = 0; i < EconCropIds.Length; i++)
                        if (EconCropIds[i] == id) return ECON_GROWTH_MULTIPLIER;
                }
            }
            catch { }
            return GROWTH_MULTIPLIER;
        }

        private static void GrowthPrefix(Wheat __instance, ref float __0)
        {
            if (!Enabled) return;

            try
            {
                // 实例方法：__instance 是 this，第一个参数是 __0（不是 __1）
                __0 *= GrowthMultFor(__instance);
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
                    fiGrow.SetValue(asset, v * 8f);   // 0.25 倍生长 = growth_time ×4
                    ExtLog.Info($"FarmSystem: 兜底生效 —— wheat.growth_time {v} → {v * 8f}");
                }
                else ExtLog.Warn("FarmSystem: 兜底失败，growth_time 字段不可用");

                // 2026-12-18 兜底时经济作物也 ×16（相对现在再 ×4）
                for (int ci = 0; ci < EconCropIds.Length; ci++)
                {
                    try
                    {
                        object ca = get.Invoke(lib, new object[] { EconCropIds[ci] });
                        if (ca == null) continue;
                        FieldInfo fg = ca.GetType().GetField("growth_time", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (fg != null && fg.FieldType == typeof(float))
                        {
                            float cv = (float)fg.GetValue(ca);
                            fg.SetValue(ca, cv * 16f);
                        }
                    }
                    catch { }
                }
            }
            catch (Exception e)
            {
                ExtLog.Warn("FarmSystem: 兜底异常 " + e.Message);
            }
        }

        // ═══════════ 工具 ═══════════

        /// <summary>2026-12-18：启动时打一次——各作物 asset 的 growth_time / wheat 标志（确认 9 种经济作物确实走 Wheat.update）。</summary>
        private static void LogGrowthDiag()
        {
            try
            {
                Type tMgr = FindGameType("AssetManager");
                if (tMgr == null) return;
                FieldInfo fi = tMgr.GetField("buildings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object lib = fi != null ? fi.GetValue(null) : null;
                if (lib == null) return;
                MethodInfo get = lib.GetType().GetMethod("get", new[] { typeof(string) });
                if (get == null) return;
                string[] ids = new string[EconCropIds.Length + 1];
                ids[0] = "wheat";
                for (int i = 0; i < EconCropIds.Length; i++) ids[i + 1] = EconCropIds[i];
                string s = "";
                for (int i = 0; i < ids.Length; i++)
                {
                    try
                    {
                        object asset = get.Invoke(lib, new object[] { ids[i] });
                        if (asset == null) { s += " " + ids[i] + "=缺;"; continue; }
                        FieldInfo fg = asset.GetType().GetField("growth_time", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        FieldInfo fw = asset.GetType().GetField("wheat", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        float gv = fg != null ? Convert.ToSingle(fg.GetValue(asset)) : -1f;
                        bool wv = fw != null && Convert.ToBoolean(fw.GetValue(asset));
                        s += " " + ids[i] + "=" + gv.ToString("0.##") + "f/" + (wv ? "W" : "-") + ";";
                    }
                    catch { }
                }
                ExtLog.Info("GrowthDiag:" + s);
            }
            catch { }
        }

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
