using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Chinese_Name;

/// <summary>
/// 2026-12-19 报错修（105 年 襄阳 无主城）：
///   城市人口归零 → 原版把城置为「无主」（city.kingdom == null）而建筑仍在；
///   小地图重绘 BuildingMapIcon.getColor 读 city.kingdom.getColor() → NullReferenceException 每帧洪流。
///   修：建筑所属城无主 / 王国失效时，用中性灰替代，不再抛（只影响无主城的小地图色）。
///   注：原方法返回 Color32（不是 Color）——prefix 的 ref __result 必须是 ref Color32，否则 Harmony IL Compile Error。
/// </summary>
public class NeutralCityMinimapPatch : IPatch
{
    public void Initialize()
    {
        try
        {
            MethodInfo m = AccessTools.Method(typeof(BuildingMapIcon), "getColor",
                new[] { typeof(int), typeof(int), typeof(Building) });
            if (m == null)
            {
                UnityEngine.Debug.LogWarning("[CN_Lineage] NeutralCityMinimapPatch: 未找到 BuildingMapIcon.getColor");
                return;
            }
            Harmony harmony = new Harmony(nameof(NeutralCityMinimapPatch));
            harmony.Patch(m, prefix: new HarmonyMethod(typeof(NeutralCityMinimapPatch), nameof(Prefix)));
            UnityEngine.Debug.Log("[CN_Lineage] NeutralCityMinimapPatch: 已挂 BuildingMapIcon.getColor（无主城建筑取色保护）");
        }
        catch (Exception e)
        {
            UnityEngine.Debug.LogWarning("[CN_Lineage] NeutralCityMinimapPatch: " + e.Message);
        }
    }

    /// <summary>建筑王国失效（已 Dispose → asset 为 null / kingdom 为 null）：直接返回中性灰（__result），跳过原方法里的 kingdom.getColor()。
    /// 2026-12-20：原方法读的是 pBuilding.kingdom（不是 city.kingdom）——上次只查了 city.kingdom 所以仍 NRE；现在按原方法同一字段判，并要求 asset 非 null。</summary>
    private static bool Prefix(Building pBuilding, ref Color32 __result)
    {
        try
        {
            if (pBuilding == null) return true;
            Kingdom k = pBuilding.kingdom;
            if (k != null && k.data != null && k.asset != null) return true;
            __result = new Color32(140, 140, 140, 255);
            return false;
        }
        catch
        {
            return true;
        }
    }
}
