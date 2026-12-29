using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Chronicle
{
    /// <summary>
    /// 城市消亡入本纪 / 实录（2026-12-24）：
    ///   · 原版 City.update 见非野王国城无单位 → City.turnCityToNeutral；
    ///     postfix 记旧国一条「某城无人，遂废。」，并在同一个本纪原记录上生成实录。
    ///   · 直接 World.world.cities.removeObject（原版唯一移除入口）→ CityManager.removeObject prefix 兜底记「某城废。」；
    ///     已由专门史笔（弃据点 / 游牧弃城 / 流寇弃寨、灭国）或本钩子记过的城，用对象级凭证跳过，避免同城两条。
    ///   · 仍存在的 StrongholdSystem 孤儿据点清理没有旧史笔，在移除前显式记「某城无主，遂废。」。
    /// 只挂城市生命周期，不改 City.update 原判定、不改城市数据；同城对象只记一次（读档/换世界由弱表自动回收）。
    /// </summary>
    internal static class CityPerishedChronicle
    {
        private static bool _installed;
        private static readonly ConditionalWeakTable<City, object> _recorded = new ConditionalWeakTable<City, object>();
        public static int Recorded;

        public static void Install(Harmony pHarmony)
        {
            if (_installed || pHarmony == null) return;
            _installed = true;

            try
            {
                MethodInfo m = HarmonyLib.AccessTools.Method(typeof(City), "turnCityToNeutral", Type.EmptyTypes);
                if (m != null)
                {
                    pHarmony.Patch(m,
                        new HarmonyMethod(typeof(CityPerishedChronicle), nameof(BeforeTurnNeutral)),
                        new HarmonyMethod(typeof(CityPerishedChronicle), nameof(AfterTurnNeutral)));
                    ExtLog.Info("CityDemise: 已挂 City.turnCityToNeutral（空城废弃入本纪/实录）");
                }
                else ExtLog.Warn("CityDemise: 未找到 City.turnCityToNeutral");
            }
            catch (Exception e) { ExtLog.Warn("CityDemise: turnCityToNeutral 挂载失败 " + e.Message); }

            try
            {
                MethodInfo m = HarmonyLib.AccessTools.Method(typeof(CityManager), "removeObject", new[] { typeof(City) });
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(CityPerishedChronicle), nameof(BeforeRemoveObject)));
                    ExtLog.Info("CityDemise: 已挂 CityManager.removeObject（城市移除兜底入本纪/实录）");
                }
                else ExtLog.Warn("CityDemise: 未找到 CityManager.removeObject");
            }
            catch (Exception e) { ExtLog.Warn("CityDemise: removeObject 挂载失败 " + e.Message); }
        }

        private static void BeforeTurnNeutral(City __instance, out Kingdom __state)
        {
            __state = null;
            try { if (__instance != null) __state = __instance.kingdom; } catch { }
        }

        private static void AfterTurnNeutral(City __instance, Kingdom __state)
        {
            try
            {
                if (__instance == null || __state == null) return;
                // setKingdom 失败时没有真废城，不记假史。
                if (ReferenceEquals(__instance.kingdom, __state)) return;
                Record(__state, __instance, "empty");
            }
            catch (Exception e) { ExtLog.Debug("CityDemise.AfterTurnNeutral: " + e.Message); }
        }

        private static void BeforeRemoveObject(City __instance)
        {
            try
            {
                if (__instance == null) return;
                Record(__instance.kingdom, __instance, "removed");
            }
            catch (Exception e) { ExtLog.Debug("CityDemise.BeforeRemoveObject: " + e.Message); }
        }

        /// <summary>已有专门史笔要写这座城的，先打凭证：兜底钩子不再重复写。</summary>
        public static void MarkRecorded(City pCity)
        {
            try
            {
                if (pCity == null) return;
                if (_recorded.TryGetValue(pCity, out _)) return;
                _recorded.Add(pCity, new object());
            }
            catch { }
        }

        /// <summary>城亡入史并打凭证。返回是否确已写入；野国/无主/本来已记过不写。</summary>
        public static bool Record(Kingdom pOldKingdom, City pCity, string pReason)
        {
            if (pOldKingdom == null || pCity == null) return false;
            try
            {
                if (pOldKingdom.data == null || pOldKingdom.wild) return false;
                if (_recorded.TryGetValue(pCity, out _)) return false;
            }
            catch { return false; }

            try
            {
                bool ok = Ext1Chronicle.CityPerished(pOldKingdom, pCity, pReason);
                if (!ok) return false;
                _recorded.Add(pCity, new object());
                Recorded++;
                string nm = pCity.name ?? "?";
                ExtLog.Info($"CityDemise: [{nm}] 城市消亡已写入本纪/实录（{pReason}）");
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("CityDemise.Record: " + e.Message);
                return false;
            }
        }
    }
}
