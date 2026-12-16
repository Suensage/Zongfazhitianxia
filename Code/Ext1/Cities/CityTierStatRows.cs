using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 需求2：在城市详情面板显示「类型 / 归化度 / 反叛概率」。
    ///
    /// ═══ 实现方式 ═══
    ///
    /// 挂 `CityWindow.showStatsRows()` 的 **Postfix**：
    /// 原方法把基础属性行都建完后，我们追加三行。
    ///
    /// 用的 API 是本体的 `StatsWindow.showStatRow(...)`：
    ///
    ///     showStatRow(string pId, object pValue,
    ///                 string pColor, MetaType pMetaType, long pMetaId,
    ///                 bool pColorText, string pIconPath,
    ///                 string pTooltipId, TooltipDataGetter pTooltipData,
    ///                 bool pLocalize)
    ///
    ///   与本体「税率」那一行是同一种写法（见 showStatsRows 的 IL）。
    ///
    /// ═══ 三行的内容 ═══
    ///
    ///   类型     直属 / 藩属 / 羁縻
    ///   归化度   整数
    ///   反叛概率 百分比（直属固定 0%）
    /// ═══
    /// </summary>
    internal static class CityTierStatRows
    {
        private static bool _patched;

        // 反射缓存
        private static MethodInfo _miShowStatRow;
        private static Type _tMetaType;
        private static object _metaCity;

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            Type tCityWindow = CityTierSystem.FindGameType("CityWindow");
            if (tCityWindow == null)
            {
                // 可能在别的命名空间
                tCityWindow = FindTypeByName("CityWindow");
            }

            if (tCityWindow == null)
            {
                ExtLog.Warn("CityTierUI: 未找到 CityWindow");
                return;
            }

            MethodInfo m = tCityWindow.GetMethod("showStatsRows",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            if (m == null)
            {
                ExtLog.Warn("CityTierUI: 未找到 showStatsRows");
                return;
            }

            try
            {
                pHarmony.Patch(m,
                    postfix: new HarmonyMethod(typeof(CityTierStatRows), nameof(StatsRowsPostfix)));
                _patched = true;
                ExtLog.Info("CityTierUI: 已挂 CityWindow.showStatsRows（追加档位三行）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("CityTierUI: 挂载失败 " + e.Message);
            }
        }

        // ═══════════ Postfix ═══════════

        /// <summary>
        /// showStatsRows 执行完后，追加三行。
        /// </summary>
        private static void StatsRowsPostfix(object __instance)
        {
            try
            {
                if (__instance == null) return;

                _window = __instance;   // ★ 记录，供 AddRow 用

                City city = GetCurrentCity(__instance);
                if (city == null) return;

                EnsureReflection();

                CityTier tier = CityNaturalization.GetTier(city);
                int nat = CityNaturalization.GetNaturalization(city);
                float chance = CityRebellionSystem.GetChance(city);

                // ① 类型
                AddRow("类型", CityNaturalization.TierName(tier), TierColor(tier));

                // ② 归化度
                AddRow("归化度", nat.ToString(), NatColor(nat));

                // ③ 反叛概率
                string chanceText = tier == CityTier.Direct
                    ? "永不"
                    : chance.ToString("P1");
                AddRow("反叛概率", chanceText, ChanceColor(chance, tier));

                // ④ 殖民地（需求21）：宗主国 / 殖民进度
                try
                {
                    if (ZongFaZhiExt.States.StateKindSystem.GetCityKind(city) == ZongFaZhiExt.States.StateKind.Colony)
                    {
                        var colK = city.kingdom;
                        var suz = ZongFaZhiExt.States.StateKindSystem.GetSuzerain(colK);
                        AddRow("宗主国", suz != null ? suz.name : "—", "E69A5B");

                        int prog = ZongFaZhiExt.States.ColonySystem.GetProgress(colK);
                        AddRow("殖民期限", prog + " / " + ZongFaZhiExt.States.ColonySystem.COLONY_YEARS + " 年（到期续约）",
                               prog >= 20 ? "E05C5C" : "9FD3E8");
                    }

                    if (ZongFaZhiExt.States.StateKindSystem.GetCityKind(city) == ZongFaZhiExt.States.StateKind.Stronghold)
                    {
                        int war = 0;
                        try { war = city.countWarriors(); } catch { }
                        AddRow("驻军", war + " / " + ZongFaZhiExt.Cities.StrongholdSystem.GARRISON_CAP + " 人", "E69A5B");
                        int sm = ZongFaZhiExt.Cities.StrongholdMutiny.GetMorale(city);
                        AddRow("军心", sm + " / 100（" + ZongFaZhiExt.Cities.StrongholdMutiny.MoraleLabel(sm) + "，低则哗变）",
                               sm < 35 ? "E05C5C" : (sm < 50 ? "E6C35B" : "9FD3E8"));
                        AddRow("居民上限", ZongFaZhiExt.Cities.StrongholdSystem.POP_MAX + " 人", "9FD3E8");
                    }
                }
                catch { }
            }
            catch (Exception e)
            {
                ExtLog.Debug("CityTierUI.StatsRowsPostfix: " + e.Message);
            }
        }

        /// <summary>取当前窗口显示的城市。</summary>
        private static City GetCurrentCity(object pWindow)
        {
            try
            {
                // CityWindow : WindowMetaGeneric<City, CityData>
                // 有 get_meta_object() 返回 City
                MethodInfo m = pWindow.GetType().GetMethod("get_meta_object",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null) return m.Invoke(pWindow, null) as City;

                // 退回：读字段
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                foreach (string n in new[] { "meta_object", "_meta_object", "<meta_object>k__BackingField" })
                {
                    FieldInfo f = pWindow.GetType().GetField(n, F)
                               ?? FindFieldUp(pWindow.GetType(), n);
                    if (f != null)
                    {
                        var v = f.GetValue(pWindow) as City;
                        if (v != null) return v;
                    }
                }
            }
            catch { }
            return null;
        }

        private static FieldInfo FindFieldUp(Type pType, string pName)
        {
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            Type t = pType;
            while (t != null && t != typeof(object))
            {
                FieldInfo f = t.GetField(pName, F);
                if (f != null) return f;
                t = t.BaseType;
            }
            return null;
        }

        // ═══════════ 反射工具 ═══════════

        private static void EnsureReflection()
        {
            if (_miShowStatRow != null) return;

            try
            {
                Type tStats = CityTierSystem.FindGameType("StatsWindow") ?? FindTypeByName("StatsWindow");
                if (tStats == null) return;

                // 取参数最多的那个重载（带颜色）
                MethodInfo best = null;
                foreach (MethodInfo m in tStats.GetMethods(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "showStatRow") continue;
                    if (best == null || m.GetParameters().Length > best.GetParameters().Length)
                        best = m;
                }
                _miShowStatRow = best;

                _tMetaType = CityTierSystem.FindGameType("MetaType") ?? FindTypeByName("MetaType");
                if (_tMetaType != null && _tMetaType.IsEnum)
                {
                    try { _metaCity = Enum.Parse(_tMetaType, "City"); } catch { }
                }
            }
            catch (Exception e)
            {
                ExtLog.Warn("CityTierUI.EnsureReflection: " + e.Message);
            }
        }

        /// <summary>调用本体的 showStatRow 添加一行。</summary>
        private static void AddRow(string pId, string pValue, string pColor)
        {
            try
            {
                if (_miShowStatRow == null) return;

                ParameterInfo[] ps = _miShowStatRow.GetParameters();

                // 参数签名（10 个）：
                //   0 string pId
                //   1 object pValue
                //   2 string pColor
                //   3 MetaType pMetaType
                //   4 long pMetaId
                //   5 bool pColorText
                //   6 string pIconPath
                //   7 string pTooltipId
                //   8 TooltipDataGetter pTooltipData
                //   9 bool pLocalize
                object[] args = new object[ps.Length];

                for (int i = 0; i < ps.Length; i++)
                {
                    Type pt = ps[i].ParameterType;

                    if (i == 0) args[i] = pId;                                  // id
                    else if (i == 1) args[i] = pValue;                          // 值
                    else if (i == 2) args[i] = pColor ?? string.Empty;          // 颜色
                    else if (pt == _tMetaType) args[i] = _metaCity;             // MetaType.City
                    else if (pt == typeof(long)) args[i] = 0L;                  // metaId
                    // pColorText=true（让数值用我们指定的颜色）\n                    // pLocalize=false（标签直接是中文原文，不需要本地化查表）\n                    else if (pt == typeof(bool)) args[i] = (i == 5);
                    else if (pt == typeof(string)) args[i] = string.Empty;      // icon / tooltip
                    else args[i] = null;                                        // 委托
                }

                _miShowStatRow.Invoke(GetStatsWindowInstance(), args);
            }
            catch (Exception e)
            {
                ExtLog.Debug("CityTierUI.AddRow: " + e.Message);
            }
        }

        /// <summary>
        /// StatsWindow 实例。
        ///
        /// CityWindow 继承链上有 StatsWindow，所以窗口实例本身就能调用 showStatRow。
        /// </summary>
        private static object GetStatsWindowInstance()
        {
            return _window;
        }

        /// <summary>当前正在绘制的窗口（StatsRowsPostfix 里设置）。</summary>
        private static object _window;

        // ═══════════ 颜色 ═══════════

        private static string TierColor(CityTier pTier)
        {
            switch (pTier)
            {
                case CityTier.Direct: return "FFD966";   // 金色
                case CityTier.Jimi: return "E69A5B";     // 橙
                default: return "9FD3E8";                // 蓝
            }
        }

        private static string NatColor(int pNat)
        {
            if (pNat >= 60) return "FFD966";
            if (pNat >= 10) return "9FD3E8";
            return "E69A5B";
        }

        private static string ChanceColor(float pChance, CityTier pTier)
        {
            if (pTier == CityTier.Direct) return "9FD3E8";
            if (pChance >= 0.5f) return "E05C5C";
            if (pChance > 0f) return "E6A55B";
            return "9FD3E8";
        }

        // ═══════════ 通用类型查找 ═══════════

        private static Type FindTypeByName(string pName)
        {
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        foreach (Type t in asm.GetTypes())
                        {
                            if (t.Name == pName) return t;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }
    }
}
