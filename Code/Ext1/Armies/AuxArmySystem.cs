using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Armies
{
    /// <summary>
    /// 旁路军队（一城多军）—— 2026-12-21。
    ///
    /// 原版 City.army 是单字段、Army._city 单城、ArmyManager.newArmy 必写 pCity.setArmy(army)。
    /// 旁路：反射 SystemManager.newObject 自建 Army，只做 army.createArmy(captain, city) + captain.setArmy(army)，
    /// **不**调用 City.setArmy → City.army 仍是原主军；新军 getCity() 指该城、World.world.armies 里有它、
    /// 成员 actor.army 指它（走原版 Army 行为/ArmyFollowSystem 行军）。
    /// 一城 = 主军（City.army）+ 0..N 支旁路军。
    ///
    /// 已处理的边界：
    ///   · 读档：Army.loadData 会 _city.setArmy(this) 把主军顶掉 → prefix 暂置 id_city=-1 跳过原版 setArmy，
    ///     postfix 直填 Army._city 回合（不经过 City.setArmy，不动主军）。
    ///   · BehCheckCityActorArmyGroup：旁路军成员不要被吸回主军（prefix 跳过）。
    ///   · 现有军队机制**一律不动**（CityBehCheckArmy / MilitaryOfficerPatch / MilitaryCommandService /
    ///     ArmyHistoryService / KingdomArmyList / MilitaryOfficerService 全部保持原样）：
    ///     它们按老规则只认 City.army 主军；旁路军只是 World.world.armies 里的另一支队，不占都尉/统帅编制。
    ///   · 正常游玩不会建旁路军（没有任何自动触发）：只有显式调用 CreateAuxArmy（招安）或临时验证开关才建。
    /// </summary>
    internal static class AuxArmySystem
    {
        internal const string KeyAux = "ext1_aux_army";
        internal const string KeyAuxKind = "ext1_aux_kind";
        internal const string KeyAuxSince = "ext1_aux_since";
        internal const string KeyAuxStrength = "ext1_aux_strength";   // 招安时的部众数（年检基线）
        internal const string KeyDemo = "ext1_aux_demo";

        private const BindingFlags All = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static bool _patched;
        private static MethodInfo _newObject;
        private static FieldInfo _cityField;

        // 临时演示（旁路走通用）：每局一次，第 4 年起给一座有主军的城加一支 2 人旁路军。招安上线后由招安接管。
        private static object _demoWorld;
        private static bool _demoChecked;
        private static int _demoCount;
        private static string _flagPath;

        /// <summary>临时验证开关：mod 的 Code 目录下有 aux_demo.flag 才跑一次 DEMO；没有则正常游玩完全不建旁路军。</summary>
        private static bool DemoFlagPresent()
        {
            try
            {
                if (_flagPath == null)
                {
                    string loc = Assembly.GetExecutingAssembly().Location ?? string.Empty;
                    string dir = loc.Length > 0 ? Path.GetDirectoryName(loc) : string.Empty;
                    _flagPath = string.IsNullOrEmpty(dir) ? string.Empty : Path.Combine(dir, "aux_demo.flag");
                }
                return _flagPath.Length > 0 && File.Exists(_flagPath);
            }
            catch { return false; }
        }

        // ══════════════════════ 查询 ══════════════════════

        internal static bool IsAux(Army pArmy)
        {
            try { return pArmy != null && pArmy.data != null && IsAuxData(pArmy.data); } catch { return false; }
        }

        private static bool IsAuxData(ArmyData pData)
        {
            if (pData == null) return false;
            bool b = false;
            try { pData.get(KeyAux, out b, false); } catch { }
            return b;
        }

        internal static string KindOf(Army pArmy)
        {
            string k = string.Empty;
            try { if (pArmy != null && pArmy.data != null) pArmy.data.get(KeyAuxKind, out k, string.Empty); } catch { }
            return k ?? string.Empty;
        }

        internal static int CountAux()
        {
            int n = 0;
            try
            {
                if (World.world == null || World.world.armies == null) return 0;
                List<Army> list = World.world.armies.list;
                for (int i = 0; i < list.Count; i++)
                {
                    Army a = list[i];
                    if (a == null || a.data == null || a.isRekt() || !a.isAlive()) continue;
                    if (IsAux(a)) n++;
                }
            }
            catch { }
            return n;
        }

        internal static List<Army> AuxOfCity(City pCity)
        {
            var result = new List<Army>();
            try
            {
                if (pCity == null || pCity.data == null || World.world == null || World.world.armies == null) return result;
                List<Army> list = World.world.armies.list;
                for (int i = 0; i < list.Count; i++)
                {
                    Army a = list[i];
                    if (a == null || a.data == null || a.isRekt() || !a.isAlive()) continue;
                    if (!IsAux(a)) continue;
                    if (a.getCity() == pCity) result.Add(a);
                }
            }
            catch { }
            return result;
        }

        internal static bool HasAuxOfCity(City pCity)
        {
            return AuxOfCity(pCity).Count > 0;
        }

        // ══════════════════════ 建 / 散 ══════════════════════

        /// <summary>建一支旁路军：队长入该军；不写 City.army（原主军不受影响）。成功返回 Army，否则 null。</summary>
        internal static Army CreateAuxArmy(City pCity, Actor pCaptain, string pKind = "aux")
        {
            try
            {
                if (pCity == null || pCity.data == null || pCity.isRekt() || pCity.kingdom == null || pCity.kingdom.data == null) return null;
                if (pCaptain == null || pCaptain.data == null || pCaptain.isRekt() || !pCaptain.isAlive()) return null;
                if (pCaptain.kingdom != pCity.kingdom) return null;

                if (_newObject == null) _newObject = ResolveNewObject();
                if (_newObject == null) { ExtLog.Warn("AuxArmy: 未找到 Armies.newObject，无法建旁路军"); return null; }

                Army army = null;
                try { army = _newObject.Invoke(World.world.armies, null) as Army; }
                catch (Exception e) { ExtLog.Warn("AuxArmy: newObject 失败 " + e.Message); return null; }
                if (army == null || army.data == null) return null;

                army.createArmy(pCaptain, pCity);
                pCaptain.setArmy(army);   // 只此一步；不调用 pCity.setArmy → City.army 保持原主军
                army.data.set(KeyAux, true);
                army.data.set(KeyAuxKind, pKind ?? "aux");
                army.data.set(KeyAuxSince, Date.getCurrentYear());

                ExtLog.Info("AuxArmy: 建旁路军 [" + (army.name ?? "?") + "] id=" + army.getID() +
                            " 城=" + (pCity.name ?? "?") + "（主军=" + (pCity.army != null ? (pCity.army.name ?? "?") : "无") +
                            "）队长=" + (pCaptain.name ?? "?") + " kind=" + (pKind ?? "aux"));
                return army;
            }
            catch (Exception e)
            {
                try { ExtLog.Warn("AuxArmy: 建旁路军异常 " + e.Message); } catch { }
                return null;
            }
        }

        /// <summary>解散一支旁路军：成员解甲（stopBeingWarrior → actor.army=null）、队长清空、脱离城 → 管理器回收。</summary>
        internal static bool DisbandAuxArmy(Army pArmy)
        {
            try
            {
                if (pArmy == null || pArmy.data == null || !IsAux(pArmy)) return false;
                long id = pArmy.getID();
                var members = new List<Actor>();
                try
                {
                    if (World.world != null && World.world.units != null)
                    {
                        var all = World.world.units.getSimpleList();
                        for (int i = 0; i < all.Count; i++)
                        {
                            Actor a = all[i];
                            if (a != null && a.army == pArmy) members.Add(a);
                        }
                    }
                }
                catch { }
                _suppressLeaveLog = true;
                try
                {
                    for (int i = 0; i < members.Count; i++)
                    {
                        try { members[i].stopBeingWarrior(); } catch { }
                    }
                }
                finally { _suppressLeaveLog = false; }
                try { pArmy.setCaptain(null); } catch { }
                try { pArmy.clearCity(); } catch { }   // _city=null, id_city=-1 → isReadyForRemoval → 回收
                ExtLog.Info("AuxArmy: 解散旁路军 id=" + id + "，遣散 " + members.Count + " 人");
                return true;
            }
            catch (Exception e)
            {
                try { ExtLog.Warn("AuxArmy: 解散旁路军异常 " + e.Message); } catch { }
                return false;
            }
        }

        internal static int DisbandAllAuxOfCity(City pCity)
        {
            int n = 0;
            try
            {
                List<Army> list = AuxOfCity(pCity);
                for (int i = 0; i < list.Count; i++) if (DisbandAuxArmy(list[i])) n++;
            }
            catch { }
            return n;
        }

        // ══════════════════════ 安装 / 挂接 ══════════════════════

        internal static void Install(Harmony pHarmony)
        {
            if (_patched) return;
            _patched = true;
            try { _cityField = typeof(Army).GetField("_city", All); } catch { }
            _newObject = ResolveNewObject();

            // 1) 读档：Army.loadData 会 _city.setArmy(this) 顶掉主军 → 旁路军读档走旁路
            try
            {
                MethodInfo m = typeof(Army).GetMethod("loadData", All, null, new[] { typeof(ArmyData) }, null);
                if (m != null)
                {
                    pHarmony.Patch(m,
                        prefix: new HarmonyMethod(typeof(AuxArmySystem), nameof(LoadDataPrefix)),
                        postfix: new HarmonyMethod(typeof(AuxArmySystem), nameof(LoadDataPostfix)));
                    ExtLog.Info("AuxArmy: 已挂 Army.loadData（旁路军读档不吃主军）");
                }
                else ExtLog.Warn("AuxArmy: 未找到 Army.loadData");
            }
            catch (Exception e) { ExtLog.Warn("AuxArmy: Army.loadData 挂载失败 " + e.Message); }

            // 2) 成员归属：旁路军成员不被 BehCheckCityActorArmyGroup 吸回主军
            PatchBeh(pHarmony, "ai.behaviours.BehCheckCityActorArmyGroup", "execute", nameof(BehGroupPrefix),
                "AuxArmy: 已挂 BehCheckCityActorArmyGroup（旁路军成员不被吸回主军）");

            // 2026-12-21 诊断：旁路军成员「莫名没了」——谁把他解甲/转军/改籍，记一行日志（不拦，只记）。
            try
            {
                MethodInfo m = typeof(Actor).GetMethod("stopBeingWarrior", All, null, Type.EmptyTypes, null);
                if (m != null)
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(AuxArmySystem), nameof(StopWarriorPrefix)));
                MethodInfo m2 = typeof(Actor).GetMethod("setArmy", All, null, new[] { typeof(Army) }, null);
                if (m2 != null)
                    pHarmony.Patch(m2, prefix: new HarmonyMethod(typeof(AuxArmySystem), nameof(SetArmyPrefix)));
                MethodInfo m3 = typeof(Army).GetMethod("disband", All, null, Type.EmptyTypes, null);
                if (m3 != null)
                    pHarmony.Patch(m3, prefix: new HarmonyMethod(typeof(AuxArmySystem), nameof(DisbandPrefix)));
                ExtLog.Info("AuxArmy: 已挂 诊断（stopBeingWarrior / setArmy / disband）→ 旁路军成员离开时记日志");
            }
            catch (Exception e) { ExtLog.Warn("AuxArmy: 诊断挂载失败 " + e.Message); }

            // 备注：现有建主军/选将等机制全部不动（不 patch CityBehCheckArmy / MilitaryOfficerPatch 等）。
            //   MilitaryOfficerService.ChooseForCity 本来就排除 actor.army != city.army 的旁路军成员、
            //   FindFirstSoldier 只挑 army==null 的人 → 重建主军不会抢旁路军的人。
        }

        private static MethodInfo ResolveNewObject()
        {
            try
            {
                for (Type t = typeof(ArmyManager); t != null; t = t.BaseType)
                {
                    MethodInfo m = t.GetMethod("newObject", All | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    if (m != null) return m;
                }
            }
            catch { }
            return null;
        }

        private static void PatchBeh(Harmony pHarmony, string pTypeName, string pMethod, string pPatchMethod, string pLog)
        {
            try
            {
                Type t = null;
                try { t = ZongFaZhiExt.Farms.FarmSystem.FindGameType(pTypeName); } catch { }
                if (t == null) { ExtLog.Warn("AuxArmy: 找不到行为类 " + pTypeName); return; }
                MethodInfo m = t.GetMethod(pMethod, All);
                if (m == null) { ExtLog.Warn("AuxArmy: 找不到 " + pTypeName + "." + pMethod); return; }
                pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(AuxArmySystem), pPatchMethod));
                ExtLog.Info(pLog);
            }
            catch (Exception e) { ExtLog.Warn("AuxArmy: PatchBeh " + pTypeName + " 失败 " + e.Message); }
        }

        // ══════════════════════ Harmony 挂点 ══════════════════════

        private static void LoadDataPrefix(Army __instance, ArmyData pData, out long __state)
        {
            __state = -1L;
            try
            {
                if (__instance == null || pData == null || !IsAuxData(pData)) return;
                long cityId = pData.id_city;
                if (cityId < 0L) return;
                City city = World.world != null && World.world.cities != null ? World.world.cities.get(cityId) : null;
                if (city == null || city.data == null || city.isRekt()) return;
                __state = cityId;
                pData.id_city = -1L;   // 让原版 loadData 的 _city = cities.get(-1) → null → 不调 _city.setArmy(this)
            }
            catch { }
        }

        private static void LoadDataPostfix(Army __instance, ArmyData pData, long __state)
        {
            try
            {
                if (__instance == null || pData == null || __state < 0L) return;
                pData.id_city = __state;
                if (_cityField != null && World.world != null && World.world.cities != null)
                {
                    City city = World.world.cities.get(__state);
                    _cityField.SetValue(__instance, city);   // 直填 _city，不经 City.setArmy
                    ExtLog.Info("AuxArmy: 读档还原旁路军 id=" + __instance.getID() + " 城=" + (city != null ? (city.name ?? "?") : "?") +
                                "（未动 city.army=" + (city != null && city.army != null ? (city.army.name ?? "?") : "无") + "）");
                }
            }
            catch { }
        }

        private static bool _suppressLeaveLog;

        private static void StopWarriorPrefix(Actor __instance)
        {
            try
            {
                if (_suppressLeaveLog) return;
                if (__instance != null && __instance.army != null && IsAux(__instance.army))
                    ExtLog.Info("AuxArmy: 旁路/中央军成员 [" + (__instance.name ?? "?") + "] 被解甲（stopBeingWarrior）→ 将离开 [" +
                                (__instance.army.name ?? "?") + "]");
            }
            catch { }
        }

        private static void SetArmyPrefix(Actor __instance, Army pObject)
        {
            try
            {
                if (_suppressLeaveLog) return;
                if (__instance == null || __instance.army == null || __instance.army == pObject) return;
                if (!IsAux(__instance.army)) return;
                ExtLog.Info("AuxArmy: 旁路/中央军成员 [" + (__instance.name ?? "?") + "] 转军：[" + (__instance.army.name ?? "?") +
                            "] → [" + (pObject != null ? (pObject.name ?? "?") : "无军") + "]");
            }
            catch { }
        }

        private static void DisbandPrefix(Army __instance)
        {
            try
            {
                if (__instance != null && IsAux(__instance)) ExtLog.Info("AuxArmy: 旁路军 [" + (__instance.name ?? "?") + "] 被 disband()");
            }
            catch { }
        }

        private static bool BehGroupPrefix(Actor pActor, ref ai.behaviours.BehResult __result)
        {
            try
            {
                if (pActor != null && pActor.army != null && IsAux(pActor.army))
                {
                    __result = ai.behaviours.BehResult.Continue;
                    return false;
                }
            }
            catch { }
            return true;
        }

        /// <summary>2026-12-22 中央军专用：把 Army._city 指到新都城（不走 City.setArmy → city.army 仍是地方主军）。</summary>
        internal static void SetArmyCityField(Army pArmy, City pCity)
        {
            try
            {
                if (pArmy == null || pCity == null || pCity.data == null) return;
                if (_cityField == null) _cityField = typeof(Army).GetField("_city", All);
                if (_cityField != null) _cityField.SetValue(pArmy, pCity);
                try { pArmy.data.id_city = pCity.getID(); } catch { }
            }
            catch { }
        }

        // ══════════════════════ 招安军年检（每年结束一次） ══════════════════════

        private static int _lastAuxYear = int.MinValue;

        /// <summary>跨年（一年结束）→ 对「招安」旁路军做一次年检（见 AnnualAuxCheck）。</summary>
        private static void AnnualCheckOnYearChange()
        {
            try
            {
                if (World.world == null || World.world.armies == null || World.world.units == null) return;
                int year = 0; try { year = Date.getCurrentYear(); } catch { }
                if (year <= 0) return;
                if (year == _lastAuxYear) return;
                if (_lastAuxYear == int.MinValue) { _lastAuxYear = year; return; }   // 首次只记年，等「年结束/跨年」再检
                _lastAuxYear = year;
                AnnualAuxCheck(year);
            }
            catch { }
        }

        /// <summary>
        /// 2026-12-21 用户定：每年结束检查一次招安的部队（kind=招安）——
        ///   · 当前人数 ≤3，或 &lt; 招安时人数的 25%  → 撤销建制（解甲遣散，清出军队列表）；
        ///   · 否则，当前人数 &lt; 招安时人数的一半 → 补到招安时人数的 75%（ceil）。
        /// 基线 = 招安时存进 army.data 的 ext1_aux_strength（= 招安时入籍人数）；旧档没有基线就先把当前人数记作基线（当次不动）。
        /// 补员来源：受降城的无军战士 → 城中成年居民（征为新兵，city.makeWarrior）→ 入旁路军。
        /// </summary>
        private static void AnnualAuxCheck(int pYear)
        {
            try
            {
                List<Army> list = World.world.armies.list;
                List<Actor> all = World.world.units.getSimpleList();
                if (list == null || all == null) return;
                var auxes = new List<Army>();
                for (int i = 0; i < list.Count; i++)
                {
                    Army a = list[i];
                    if (a == null || a.data == null || a.isRekt() || !a.isAlive()) continue;
                    if (!IsAux(a)) continue;
                    if (KindOf(a) != "招安") continue;
                    auxes.Add(a);
                }
                for (int i = 0; i < auxes.Count; i++)
                {
                    Army a = auxes[i];
                    string nm = a.name ?? "?";
                    long aid = -1L; try { aid = a.getID(); } catch { }
                    int count = 0;
                    for (int u = 0; u < all.Count; u++)
                    {
                        Actor x = all[u];
                        if (x == null || x.data == null || x.army != a) continue;
                        bool alive = false; try { alive = x.isAlive(); } catch { }
                        if (alive) count++;
                    }
                    if (count <= 0) continue;   // 已无成员：MaintainAuxArmies 会撤销
                    int strength = 0;
                    try { a.data.get(KeyAuxStrength, out strength, 0); } catch { }
                    if (strength <= 0)
                    {
                        // 旧档 / 没有基线：把当前人数记为基线，当次不动
                        try { a.data.set(KeyAuxStrength, count); } catch { }
                        continue;
                    }
                    if (count <= 3 || count * 4 < strength)
                    {
                        // 2026-12-22 用户定：撤销编制的招安军，剩余人员 → 编入中央军（若无中央军/编入失败 → 照旧解甲遣散）。
                        int merged = 0;
                        try { merged = TryMergeIntoCentral(a, pYear); } catch { merged = 0; }
                        if (merged > 0)
                        {
                            ExtLog.Info("AuxArmy: 旁路军 [" + nm + "] id=" + aid + " 年检（" + pYear + " 年终）：人 " + count +
                                        " ≤3 或不足招安时 " + strength + " 人的 25% → 撤销建制，余 " + merged + " 人编入中央军");
                            continue;
                        }
                        try { DisbandAuxArmy(a); } catch { }
                        try { World.world.armies.removeObject(a); } catch { }
                        ExtLog.Info("AuxArmy: 旁路军 [" + nm + "] id=" + aid + " 年检（" + pYear + " 年终）：人 " + count +
                                    " ≤3 或不足招安时 " + strength + " 人的 25% → 撤销建制，遣散 " + count + " 人（无中央军可编入）");
                        continue;
                    }
                    if (count * 2 < strength)
                    {
                        int target = (int)Math.Ceiling(strength * 0.75);
                        int need = target - count;
                        if (need <= 0) continue;
                        int got = ReplenishAuxArmy(a, need);
                        ExtLog.Info("AuxArmy: 旁路军 [" + nm + "] id=" + aid + " 年检（" + pYear + " 年终）：人 " + count +
                                    " 不足招安时 " + strength + " 人的一半 → 补员 " + got + "/" + need + " → 现 " + (count + got) +
                                    "（目标 " + target + "＝75%）" + (got < need ? "；候补不足，只补到 " + (count + got) : ""));
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 2026-12-22：撤销编制的「招安」旁路军 → 剩余成员编入本国中央军（改籍都城、补战士、setArmy(central)）。
        /// 返回编入人数；0 = 没有中央军 / 都城不可用 / 没迁成（调用方照旧解甲遣散）。
        /// </summary>
        private static int TryMergeIntoCentral(Army pAux, int pYear)
        {
            int moved = 0;
            try
            {
                if (pAux == null || pAux.data == null) return 0;
                Kingdom k = null;
                try { City kc = pAux.getCity(); if (kc != null && kc.data != null) k = kc.kingdom; } catch { }
                if (k == null) { try { k = pAux.getKingdom(); } catch { } }
                if (k == null || k.data == null) return 0;
                Army central = CentralArmySystem.FindCentral(k);
                if (central == null || central.data == null || central.isRekt() || !central.isAlive()) return 0;
                City cap = null; try { cap = k.capital; } catch { }
                if (cap == null || cap.data == null || cap.isRekt() || !cap.isAlive()) return 0;

                var members = new List<Actor>();
                List<Actor> all = World.world.units.getSimpleList();
                for (int i = 0; i < all.Count; i++)
                {
                    Actor x = all[i];
                    if (x == null || x.data == null || x.army != pAux) continue;
                    members.Add(x);
                }
                for (int i = 0; i < members.Count; i++)
                {
                    Actor x = members[i];
                    try
                    {
                        if (!x.isAlive() || x.asset == null || x.asset.is_boat) continue;
                        if (x.city != cap) x.joinCity(cap);              // 改籍都城（中央军驻京）
                        if (!x.isWarrior()) { try { cap.makeWarrior(x); } catch { } }
                        x.setArmy(central);
                        if (x.army == central) moved++;
                    }
                    catch { }
                }
                if (moved > 0)
                {
                    try { Chinese_Name.debug.LineageLedger.AddAnnalEventForKingdom(k, pYear,
                        "裁招安军「" + (pAux.name ?? "?") + "」，余 " + moved + " 人编入中央军「" + (central.name ?? "?") + "」。"); } catch { }
                }
                // 没迁成的（不在的/死的）照旧解甲；清队长/离城 → 调用方/这里移除
                try { DisbandAuxArmy(pAux); } catch { }
                try { World.world.armies.removeObject(pAux); } catch { }
                return moved;
            }
            catch { return moved; }
        }

        private static bool CanReplenish(Actor x, City city, Kingdom kingdom)
        {
            try
            {
                if (x == null || x.data == null || x.asset == null) return false;
                if (!x.isAlive() || x.asset.is_boat) return false;
                if (x.city != city || x.kingdom != kingdom) return false;
                if (x.army != null) return false;
                if (x.isKing() || x.isCityLeader()) return false;
                if (!x.isAdult()) return false;
                if (!x.isKingdomCiv()) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>给招安旁路军补 pNeed 人：先挑受降城的无军战士，再征城中成年居民为新兵（city.makeWarrior → setArmy）。</summary>
        private static int ReplenishAuxArmy(Army pArmy, int pNeed)
        {
            int got = 0;
            try
            {
                City city = pArmy.getCity();
                if (city == null || city.data == null || city.kingdom == null || city.isRekt()) return 0;
                Kingdom kingdom = city.kingdom;
                var all = World.world.units.getSimpleList();
                // 1) 无军战士
                for (int i = 0; i < all.Count && got < pNeed; i++)
                {
                    Actor x = all[i];
                    if (!CanReplenish(x, city, kingdom) || !x.isWarrior()) continue;
                    try { x.setArmy(pArmy); got++; } catch { }
                }
                // 2) 城中成年居民 → 征为新兵
                for (int i = 0; i < all.Count && got < pNeed; i++)
                {
                    Actor x = all[i];
                    if (!CanReplenish(x, city, kingdom) || x.isWarrior()) continue;
                    try
                    {
                        city.makeWarrior(x);
                        x.setArmy(pArmy);
                        got++;
                    }
                    catch { }
                }
            }
            catch { }
            return got;
        }

        // ══════════════════════ 维护（旁路军专属；正常单军流程无关） ══════════════════════

        private static int _maintainFrame;

        /// <summary>
        /// 2026-12-21 验收修：旁路军「有的军队根本没人」。
        ///   原版 City.checkArmyExistence 只管 city.army 主军：旁路军的成员全死/全走后，没人清它 →
        ///   hasCity() 仍真 → isReadyForRemoval 假 → 永远挂在「本国军队」列表里显示 0 人。
        ///   这里每 20 帧扫一遍旁路军：
        ///     · 全世界已无 actor.army == 它 → 撤销（Disband + removeObject，清出列表）；
        ///     · 有成员但 units 列表没刷 → setDirtyUnits 催重建；
        ///     · 队长缺位（原版补缺经 MilitaryOfficerPatch 只认主军，会返回 null）→ 从在册成员里选一个继任。
        /// </summary>
        private static void MaintainAuxArmies()
        {
            try
            {
                _maintainFrame++;
                if ((_maintainFrame % 20) != 0) return;
                if (World.world == null || World.world.armies == null || World.world.units == null) return;
                List<Army> list = World.world.armies.list;
                List<Actor> all = World.world.units.getSimpleList();
                if (list == null || all == null) return;
                List<Army> auxes = new List<Army>();
                for (int i = 0; i < list.Count; i++)
                {
                    Army a = list[i];
                    if (a == null || a.data == null || a.isRekt() || !a.isAlive()) continue;
                    if (!IsAux(a)) continue;
                    if (KindOf(a) == "中央军") continue;   // 2026-12-22：中央军由 CentralArmySystem.MaintainCentral 单独管（国亡/迁都/校尉选武将）
                    auxes.Add(a);
                }
                for (int i = 0; i < auxes.Count; i++)
                {
                    Army a = auxes[i];
                    long aid = -1L; try { aid = a.getID(); } catch { }
                    int attached = 0;
                    for (int u = 0; u < all.Count; u++)
                    {
                        Actor x = all[u];
                        if (x == null || x.data == null || x.army != a) continue;
                        bool alive = false; try { alive = x.isAlive(); } catch { }
                        if (!alive) continue;
                        attached++;
                    }
                    if (attached <= 0)
                    {
                        string nm = a.name ?? "?";
                        try { DisbandAuxArmy(a); } catch { }
                        try { World.world.armies.removeObject(a); } catch { }
                        ExtLog.Info("AuxArmy: 旁路军 [" + nm + "] id=" + aid + " 已无成员 → 撤销（清出军队列表）");
                        continue;
                    }
                    int cnt = 0; try { cnt = a.countUnits(); } catch { }
                    if (cnt <= 0)
                    {
                        try { World.world.armies.setDirtyUnits(a); } catch { }
                    }
                    bool hasCap = false; try { hasCap = a.hasCaptain(); } catch { }
                    if (!hasCap)
                    {
                        Actor pick = null;
                        for (int u = 0; u < all.Count; u++)
                        {
                            Actor x = all[u];
                            if (x == null || x.data == null || x.army != a) continue;
                            bool alive = false; try { alive = x.isAlive(); } catch { }
                            if (!alive) continue;
                            if (!x.isKingdomCiv()) continue;
                            pick = x; break;
                        }
                        if (pick != null)
                        {
                            try
                            {
                                a.setCaptain(pick, false);
                                ExtLog.Info("AuxArmy: 旁路军 [" + (a.name ?? "?") + "] 队长缺位 → " + (pick.name ?? "?") + " 继任");
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
        }

        // ══════════════════════ 临时演示（旁路走通） ══════════════════════

        /// <summary>每局一次：第 4 年起，找一座有主军（≥4 人）的正常城，抽 2 人建一支旁路军，验证旁路。</summary>
        internal static void Tick()
        {
            try
            {
                if (World.world == null || World.world.armies == null || World.world.cities == null ||
                    World.world.kingdoms == null || World.world.units == null) return;
                if (!ReferenceEquals(_demoWorld, World.world))
                {
                    _demoWorld = World.world;
                    _demoChecked = false;
                    _demoCount = 0;
                    _lastAuxYear = int.MinValue;
                }
                MaintainAuxArmies();   // 2026-12-21：旁路军「没人了就撤销」+ 队长缺位补任（原版只管主军）
                AnnualCheckOnYearChange();   // 2026-12-21：每年结束（跨年）检查招安军 → 补员 / 撤销建制
                if (_demoChecked) return;
                if (!DemoFlagPresent()) { _demoChecked = true; return; }   // 没开验证开关 → 正常游玩不建旁路军
                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (year < 4) return;

                if (CountAux() > 0) { _demoChecked = true; return; }   // 已有旁路军（存档里/招安建的）→ 不再演示
                _demoCount++;
                if ((_demoCount % 30) != 0) return;   // 每 30 帧才扫一次

                City best = null;
                Army primary = null;
                List<City> cities = World.world.cities.list;
                for (int i = 0; i < cities.Count; i++)
                {
                    City c = cities[i];
                    if (c == null || c.data == null || c.isRekt()) continue;
                    if (c.kingdom == null || c.kingdom.data == null || c.kingdom.isRekt()) continue;
                    bool demoDone = false;
                    try { c.data.get(KeyDemo, out demoDone, false); } catch { }
                    if (demoDone) continue;
                    bool bandit = false;
                    try { bandit = ZongFaZhiExt.States.StateKindSystem.IsBandit(c.kingdom); } catch { }
                    if (bandit) continue;
                    Army a = c.army;
                    if (a == null || a.data == null || a.isRekt() || !a.isAlive()) continue;
                    if (a.countUnits() < 4) continue;
                    Actor cap = a.getCaptain();
                    if (cap == null || cap.data == null || !cap.isAlive()) continue;
                    best = c; primary = a;
                    break;
                }
                if (best == null || primary == null) return;

                List<Actor> units = primary.units;
                Actor leader = null;
                var extra = new List<Actor>();
                for (int i = 0; i < units.Count && extra.Count < 1; i++)
                {
                    Actor u = units[i];
                    if (u == null || u.data == null || !u.isAlive() || !u.isKingdomCiv()) continue;
                    if (u == primary.getCaptain()) continue;
                    if (u.army != primary) continue;
                    if (leader == null) leader = u; else extra.Add(u);
                    if (leader != null && extra.Count >= 1) break;
                }
                if (leader == null) return;

                Army aux = CreateAuxArmy(best, leader, "demo");
                if (aux == null) return;
                for (int i = 0; i < extra.Count; i++) extra[i].setArmy(aux);
                try { best.data.set(KeyDemo, true); } catch { }
                _demoChecked = true;
                ExtLog.Info("AuxArmy: DEMO（临时演示，招安上线后由招安接管）城=[" + (best.name ?? "?") +
                            "] 主军=[" + (primary.name ?? "?") + "] 抽 " + (1 + extra.Count) + " 人另建旁路军 [" +
                            (aux.name ?? "?") + "]，队长=" + (leader.name ?? "?") +
                            "；城.army 仍=" + (best.army != null ? (best.army.name ?? "?") : "无"));
            }
            catch (Exception e)
            {
                try { ExtLog.Warn("AuxArmy: Tick 异常 " + e.Message); } catch { }
            }
        }
    }
}
