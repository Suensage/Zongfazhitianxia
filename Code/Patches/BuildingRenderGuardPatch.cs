using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Chinese_Name;

/// <summary>
/// 2026-12-19 报错修：BuildingManager.precalculateRenderDataParallel NRE
///   （BuildingManager.cs:510  tRenderColors[i] = building.kingdom.asset.color_building → kingdom null）。
/// 可见建筑数组 `_array_visible_buildings` 里混进了已 Dispose 的建筑（kingdom/data/asset 为 null）→ 每帧 NRE。
/// 修：在 precalculateRenderDataParallel 之前把可见数组里「已失数据」的建筑就地剔除（压缩数组 + 改 _visible_buildings_count），
/// 原方法随后只对健康建筑算渲染数据（precalculateRenderDataNormal 同一数组/计数也一起受益）。只动渲染可见表，不动世界状态。
/// </summary>
public class BuildingRenderGuardPatch : IPatch
{
    private static FieldInfo _fArr, _fCount;
    private static int _dropped;

    public void Initialize()
    {
        try
        {
            Type bm = typeof(BuildingManager);
            MethodInfo m = AccessTools.Method(bm, "precalculateRenderDataParallel", Type.EmptyTypes);
            if (m == null)
            {
                Debug.LogWarning("[CN_Lineage] BuildingRenderGuardPatch: 未找到 BuildingManager.precalculateRenderDataParallel");
                return;
            }
            _fArr = AccessTools.Field(bm, "_array_visible_buildings");
            _fCount = AccessTools.Field(bm, "_visible_buildings_count");
            if (_fArr == null || _fCount == null)
            {
                Debug.LogWarning("[CN_Lineage] BuildingRenderGuardPatch: 找不到可见建筑数组字段");
                return;
            }
            new Harmony(nameof(BuildingRenderGuardPatch)).Patch(m,
                prefix: new HarmonyMethod(typeof(BuildingRenderGuardPatch), nameof(Prefix)));
            Debug.Log("[CN_Lineage] BuildingRenderGuardPatch: 已挂 BuildingManager.precalculateRenderDataParallel（剔除已失数据的可见建筑）");
        }
        catch (Exception e) { Debug.LogWarning("[CN_Lineage] BuildingRenderGuardPatch: " + e.Message); }
    }

    private static void Prefix(BuildingManager __instance)
    {
        try
        {
            Building[] arr = _fArr.GetValue(__instance) as Building[];
            if (arr == null) return;
            int n = (int)_fCount.GetValue(__instance);
            if (n <= 0 || n > arr.Length) return;
            int w = 0;
            int repaired = 0;
            for (int i = 0; i < n; i++)
            {
                Building b = arr[i];
                bool ok = false;
                try
                {
                    ok = b != null && b.data != null && b.asset != null && b.kingdom != null
                         && b.kingdom.asset != null && b.kingdom.data != null;
                }
                catch { ok = false; }
                // 2026-12-20：先尝试修——建筑 kingdom 指向已注销的王国（asset==null）→ 改挂到所在城当前的王国
                if (!ok && b != null && b.data != null && b.asset != null)
                {
                    try
                    {
                        City c = b.city;
                        Kingdom ck = c != null ? c.kingdom : null;
                        if (ck != null && ck.asset != null && ck.data != null
                            && (b.kingdom == null || b.kingdom.asset == null))
                        {
                            b.setKingdomCiv(ck);
                            repaired++;
                            ok = b.kingdom == ck;
                        }
                    }
                    catch { ok = false; }
                }
                if (!ok) continue;
                if (w != i) arr[w] = b;
                w++;
            }
            if (repaired > 0)
                Debug.Log("[CN_Lineage] BuildingRenderGuard: 修复 " + repaired + " 座建筑的失效王国归属（改挂所在城王国）");
            if (w < n)
            {
                for (int i = w; i < n; i++) arr[i] = null;
                _fCount.SetValue(__instance, w);
                _dropped += n - w;
                if (_dropped <= 8)
                    Debug.Log("[CN_Lineage] BuildingRenderGuard: 可见建筑表剔掉 " + (n - w) + " 座已失数据的（累计 " + _dropped + "）");
            }
        }
        catch { }
    }
}
