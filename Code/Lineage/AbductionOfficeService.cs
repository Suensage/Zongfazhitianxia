using System;
using System.Collections.Generic;
using System.Reflection;
using Chinese_Name.debug;
using Chinese_Name.utils;
using HarmonyLib;

namespace Chinese_Name.lineage;

/// <summary>
/// 2026-12-19：劫掠掳走「有职位者」→ 失原职、成普通平民；并写明「因掠失职/失位」。
///   王位：LineageLedger.EndReignByAbduction（ReignEndKind.Captured）+ Kingdom.removeKing（之后由继承内核另立新君）；
///   太守：City.removeLeader（之后 CityBehCheckLeader → MagistrateService 补选）；
///   都尉：Army.setCaptain(null)（之后 MilitaryOfficerService 补缺；将领事实随改籍结任）。
/// 必须在 joinCity(掠方城) 之前调用（此时 actor.kingdom/city 尚是被掠城）。
/// </summary>
internal static class AbductionOfficeService
{
    private static readonly MethodInfo SetProfession = AccessTools.Method(typeof(Actor), "setProfession",
        new[] { typeof(UnitProfession), typeof(bool) });
    private static readonly MethodInfo RemoveKing = AccessTools.Method(typeof(Kingdom), "removeKing");

    /// <summary>剥去原职；返回失职说明（「王位」「X城太守之职」「X城都尉之职」，多项以「、」连）；无职返回空串。</summary>
    internal static string StripOnAbduction(Actor actor, City victim, City raider)
    {
        if (actor == null || actor.data == null || victim == null || victim.data == null) return string.Empty;
        List<string> lost = new List<string>();
        Kingdom kingdom = victim.kingdom;
        int year = Date.getCurrentYear();
        bool wasKing = kingdom != null && kingdom.data != null && kingdom.king == actor;
        bool wasLeader = victim.leader == actor;
        bool wasCaptain = victim.army != null && victim.army.data != null && victim.army.getCaptain() == actor;
        string cityName = victim.name ?? string.Empty;

        if (wasKing)
        {
            try
            {
                if (LineageLedger.EndReignByAbduction(kingdom, actor, raider != null ? raider.kingdom : null, year))
                    lost.Add("王位");
            }
            catch (Exception e) { ModClass.LogWarning("被掠失王位记账失败：" + e.Message); }
            try
            {
                if (kingdom.king == actor && RemoveKing != null) RemoveKing.Invoke(kingdom, null);
            }
            catch (Exception e) { ModClass.LogWarning("被掠国王去位失败：" + e.Message); }
        }
        if (wasLeader)
        {
            try
            {
                if (victim.leader == actor) victim.removeLeader();
                if (victim.leader != actor) lost.Add(cityName + "太守之职");
            }
            catch (Exception e) { ModClass.LogWarning("被掠太守去职失败：" + e.Message); }
        }
        if (wasCaptain)
        {
            try
            {
                if (victim.army != null && victim.army.getCaptain() == actor) victim.army.setCaptain(null, false);
                if (victim.army == null || victim.army.getCaptain() != actor) lost.Add(cityName + "都尉之职");
            }
            catch (Exception e) { ModClass.LogWarning("被掠都尉去职失败：" + e.Message); }
        }
        if (lost.Count > 0)
        {
            // 成为普通平民：卸武、归 Unit 职业（不再以官身/兵身留任）。
            try { if (actor.isWarrior()) actor.stopBeingWarrior(); } catch { }
            try { SetProfession?.Invoke(actor, new object[] { UnitProfession.Unit, true }); } catch { }
        }
        return lost.Count == 0 ? string.Empty : string.Join("、", lost.ToArray());
    }
}
