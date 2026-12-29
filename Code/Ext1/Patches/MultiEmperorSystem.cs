using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 需求5：帝制降级到大区尺度 —— 每大区一位皇帝。
    ///
    /// ═══ 问题 ═══
    ///
    /// 本体 `ImperialSystem.Annual()` 第 61-83 行强制「只许一帝」：
    ///
    ///     if (record.regime != RegimeEmpire) continue;
    ///     if (emperor != null)
    ///     {
    ///         Dethrone(record, year);        // ← 第二个及以后的皇帝被降回王
    ///         continue;
    ///     }
    ///     emperor = kingdom;
    ///
    /// 这意味着扩展即使让各国按大区达标，也永远只能有一个皇帝。
    ///
    /// ═══ 解决思路：Prefix 临时瞒天过海 ═══
    ///
        /// 不去改 Annual 的方法体，而是在它执行前用前缀适配：
        ///
        ///   ① Prefix（Annual 执行前）
        ///      先撤非法殖民地/流寇帝号；再按首都所在大区真正分组，同一大区只保留最早称帝者，
        ///      其余调用ImperialSystem正常废黜（事件原因same_region、20年冷却、刷新阶段），绝不恢复。
        ///      对跨大区各自合法的多位皇帝，Annual期间只留一位可见，其余临时regime=0。
        ///
        ///   ② Postfix（Annual 执行后）
        ///      只恢复跨区合法、被临时降级的皇帝；同区重复者不在恢复名单。
        ///
        /// ═══ 2026-12-28 重大修复 ═══
        /// 此前版本只做了第①步的“除第一位外全降0”，完全没有按大区分组，且Postfix全部恢复，
        /// 导致每大区一帝只是假象。实机上局195个年度出现2–5帝并存。现在必须真废黜同区重复者。
    ///
    /// ═══ 帝号归属怎么存 ═══
    ///
    /// **不存。** 每次实时按 `FindAreaOf(kingdom.capital.getTile())` 计算。
    ///
    /// 原因：CountryRecord 是 internal sealed，走 JSON 存档，扩展无法加字段。
    /// 好处：大区重划后自动跟随，读档后立刻正确，零持久化负担。
    /// ═══
    /// </summary>
    internal static class MultiEmperorSystem
    {
        private static bool _patched;

        /// <summary>Prefix 里临时降级的记录：record → 原 regime。</summary>
        private static readonly List<KeyValuePair<object, int>> _temporarilyDemoted =
            new List<KeyValuePair<object, int>>();

        // 诊断
        public static int EmpiresSeen, Kept, Demoted, Restored, RevokedDuplicates;
        private static int _lastEmperorCount = -1;

        /// <summary>
        /// 当前所有皇帝的国家 ID（含本轮被临时降级的）。
        /// 供 GeoRegionImperialPatch 判断「已称帝」，避免重复认领。
        /// </summary>
        public static readonly HashSet<long> KnownEmperorIds = new HashSet<long>();

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            if (!ImperialBridge.Available)
            {
                ExtLog.Warn("MultiEmperor: ImperialBridge 不可用，多帝系统未启用");
                return;
            }

            Type sys = ZfzBridge.FindType("Chinese_Name.lineage.ImperialSystem");
            if (sys == null)
            {
                ExtLog.Warn("MultiEmperor: 未找到 ImperialSystem");
                return;
            }

            MethodInfo target = ZfzBridge.FindMethod(sys, "Annual", 0);
            if (target == null)
            {
                ExtLog.Warn("MultiEmperor: 未找到 Annual");
                return;
            }

            try
            {
                pHarmony.Patch(target,
                    prefix: new HarmonyMethod(typeof(MultiEmperorSystem), nameof(Prefix)),
                    postfix: new HarmonyMethod(typeof(MultiEmperorSystem), nameof(Postfix)));

                _patched = true;
                ExtLog.Info("MultiEmperor: 已挂载 ImperialSystem.Annual (prefix+postfix)");
            }
            catch (Exception e)
            {
                ExtLog.Warn("MultiEmperor: 挂载失败 " + e.Message);
            }
        }

        // ═══════════ Annual 执行前 ═══════════

        /// <summary>
        /// 清非法国体帝号、永久废黜同区重复帝，再仅临时降级跨区合法皇帝供Annual运行。
        /// </summary>
        private static void Prefix()
        {
            _temporarilyDemoted.Clear();
            KnownEmperorIds.Clear();

            try
            {
                List<KeyValuePair<long, object>> empires = ImperialBridge.AllEmpires();

                // 2026-12-28：殖民地与流寇不得称帝。先撤销旧档/本年度已落在这些非法国体上的帝号，
                // 并从本轮可见皇帝集合剔除，避免Prefix临时降级、Postfix又把它恢复回去。
                int impYear = Date.getCurrentYear();
                for (int i = empires.Count - 1; i >= 0; i--)
                {
                    KeyValuePair<long, object> candidate = empires[i];
                    Kingdom illegal = FindKingdom(candidate.Key);
                    if (illegal == null || !Chinese_Name.lineage.ImperialSystem.IsImperialIneligibleKind(illegal)) continue;
                    string why = Chinese_Name.lineage.ImperialSystem.ImperialIneligibleKind(illegal);
                    if (Chinese_Name.lineage.ImperialSystem.RevokeIllegalEmpire(illegal, impYear))
                        ExtLog.Info($"MultiEmperor: [{illegal.name ?? "?"}] 是{(why == "colony" ? "殖民地" : "流寇")}，撤销旧帝号");
                    empires.RemoveAt(i);
                }

                // 2026-12-28 上一版严重缺陷：只把“除第一位外”的皇帝临时降0，Annual后全部恢复，
                // 完全没有按大区分组，所以同区可以同时保留2–5位皇帝（上局195年、最多5位）。
                // 现在必须真废黜同区重复者；只有不同大区各自合法的皇帝才在Annual期间临时隐去、之后恢复。
                List<GeoRegion.Area> areas = GetAreas();
                if (areas != null && areas.Count > 0 && empires.Count > 1)
                {
                    Dictionary<int, List<KeyValuePair<long, object>>> byArea =
                        new Dictionary<int, List<KeyValuePair<long, object>>>();
                    for (int i = 0; i < empires.Count; i++)
                    {
                        KeyValuePair<long, object> candidate = empires[i];
                        Kingdom kingdom = FindKingdom(candidate.Key);
                        if (kingdom == null) continue;
                        int areaId = AreaIdOfCapital(kingdom, areas);
                        if (areaId < 0) continue; // 首都不在任何可识别大区：不凭不明地域乱撤合法帝号
                        List<KeyValuePair<long, object>> group;
                        if (!byArea.TryGetValue(areaId, out group))
                        {
                            group = new List<KeyValuePair<long, object>>();
                            byArea[areaId] = group;
                        }
                        group.Add(candidate);
                    }
                    HashSet<long> revoked = new HashSet<long>();
                    foreach (KeyValuePair<int, List<KeyValuePair<long, object>>> entry in byArea)
                    {
                        List<KeyValuePair<long, object>> group = entry.Value;
                        if (group.Count <= 1) continue;
                        // 同区只保留最早称帝者（founded earliest）；年份失载排后，再以较小王国ID稳定裁决。
                        int winnerIndex = 0;
                        int bestSince = ImperialBridge.GetImperialSinceYear(group[0].Value);
                        if (bestSince < 0) bestSince = int.MaxValue;
                        long bestId = group[0].Key;
                        for (int i = 1; i < group.Count; i++)
                        {
                            int since = ImperialBridge.GetImperialSinceYear(group[i].Value);
                            if (since < 0) since = int.MaxValue;
                            if (since < bestSince || (since == bestSince && group[i].Key < bestId))
                            {
                                winnerIndex = i; bestSince = since; bestId = group[i].Key;
                            }
                        }
                        Kingdom winner = FindKingdom(group[winnerIndex].Key);
                        string winnerName = winner != null ? (winner.name ?? "?") : "?";
                        for (int i = 0; i < group.Count; i++)
                        {
                            if (i == winnerIndex) continue;
                            KeyValuePair<long, object> duplicate = group[i];
                            Kingdom loser = FindKingdom(duplicate.Key);
                            if (loser == null) continue;
                            if (Chinese_Name.lineage.ImperialSystem.RevokeSameRegionDuplicate(loser, impYear))
                            {
                                revoked.Add(duplicate.Key);
                                RevokedDuplicates++;
                                ExtLog.Info($"MultiEmperor: [{loser.name ?? "?"}] 与 [{winnerName}] 同属大区#{entry.Key}，撤销重复帝号（保留最早称帝者；冷却{Chinese_Name.constants.LineageRules.IMPERIAL_RECLAIM_COOLDOWN}年）");
                            }
                        }
                    }
                    if (revoked.Count > 0)
                        empires.RemoveAll(kv => revoked.Contains(kv.Key));
                }

                // 记住「谁是皇帝」，即使本次被临时降级。
                // GeoRegionImperialPatch 用它判断「已称帝」，
                // 否则会把临时降级看成「不是皇帝」而重复认领。
                foreach (KeyValuePair<long, object> kv in empires)
                    KnownEmperorIds.Add(kv.Key);

                EmpiresSeen = empires.Count;
                if (empires.Count <= 1) return;

                // ═══ 为什么只保留一位可见 ═══
                //
                // ImperialSystem.Annual 里有一段「只许一帝」的强制清理：
                //     foreach (rec in LineageLedger.Countries())
                //         if (rec != 当前皇帝 && rec.regime == 1) Dethrone(rec);
                //
                // 它**不看大区**——只要不是「当前皇帝」，一律废黜。
                // 所以跨区的两位皇帝不能同时以 regime=1 出现在 Annual 眼里，
                // 否则后一位必被废。
                //
                // 做法：Annual 执行期间只让第一位保持 regime=1，
                // 其余全部临时降为 0，Postfix 里再恢复。
                // ═══

                long primary = empires[0].Key;

                foreach (KeyValuePair<long, object> kv in empires)
                {
                    if (kv.Key == primary) continue;

                    int oldRegime = ImperialBridge.GetRegime(kv.Value);
                    if (oldRegime != 1) continue;

                    if (ImperialBridge.SetRegime(kv.Value, 0))
                    {
                        _temporarilyDemoted.Add(new KeyValuePair<object, int>(kv.Value, oldRegime));
                        Demoted++;
                    }
                }

                Kept = EmpiresSeen - _temporarilyDemoted.Count;

                ExtLog.Info($"MultiEmperor: 帝 {EmpiresSeen} 位，保留 1 位可见，" +
                            $"临时降级 {_temporarilyDemoted.Count} 位");

                // 帝数变化 → 记入国史
                if (EmpiresSeen != _lastEmperorCount)
                {
                    try
                    {
                        if (EmpiresSeen > 1)
                        {
                            string n1 = "", n2 = "";
                            int idx = 0;
                            foreach (var kv in empires)
                            {
                                Kingdom kk = FindKingdom(kv.Key);
                                if (kk == null) continue;
                                if (idx == 0) n1 = kk.name ?? "?";
                                else { n2 = kk.name ?? "?"; break; }
                                idx++;
                            }

                            if (!string.IsNullOrEmpty(n1) && !string.IsNullOrEmpty(n2))
                            {
                                Kingdom k1 = FindKingdom(primary);
                                if (k1 != null)
                                    ZongFaZhiExt.Chronicle.Ext1Chronicle.MultiEmperor(k1, n2);
                            }
                        }
                    }
                    catch { }

                    _lastEmperorCount = EmpiresSeen;
                }
            }
            catch (Exception e)
            {
                ExtLog.Warn("MultiEmperor.Prefix 异常: " + e.Message);
                RestoreAll();
            }
        }

        // ═══════════ Annual 执行后 ═══════════

        /// <summary>
        /// 恢复 Prefix 里临时降级的皇帝。
        ///
        /// 注意：如果 Annual 期间这些国家被真正 Dethrone（regime 已经是 0 且不该恢复），
        /// 我们仍然恢复 —— 因为 Annual 的 Dethrone 只会作用于它看到的帝王，
        /// 而我们降级的那些在 Annual 眼里一直是王国，不会被动。
        /// </summary>
        private static void Postfix()
        {
            RestoreAll();
        }

        private static void RestoreAll()
        {
            if (_temporarilyDemoted.Count == 0) return;

            int restored = 0;

            foreach (KeyValuePair<object, int> kv in _temporarilyDemoted)
            {
                try
                {
                    object record = kv.Key;
                    if (record == null) continue;

                    // 只恢复还是 0 的（若已被别的逻辑改成别的值，不动）
                    if (ImperialBridge.GetRegime(record) != 0) continue;
                    // 即使年度期间才取得殖民地标记，也不得把原帝号恢复回去。
                    Kingdom restoredKingdom = FindKingdom(ImperialBridge.GetKingdomId(record));
                    if (restoredKingdom != null && Chinese_Name.lineage.ImperialSystem.IsImperialIneligibleKind(restoredKingdom)) continue;

                    if (ImperialBridge.SetRegime(record, kv.Value)) restored++;
                }
                catch { }
            }

            Restored += restored;

            ExtLog.Info($"MultiEmperor: 恢复 {restored} 位皇帝（累计恢复 {Restored}）");

            _temporarilyDemoted.Clear();
        }

        // ═══════════ 工具 ═══════════

        /// <summary>取大区列表（复用绘制层缓存的，避免重复划分）。</summary>
        private static List<GeoRegion.Area> GetAreas()
        {
            try
            {
                List<GeoRegion.Area> a = GeoRegionMapPainter.Areas;
                if (a != null && a.Count > 0) return a;
            }
            catch { }

            // 退回：自己算一次
            try
            {
                int land = GeoRegion.WorldLand();
                if (land > 0) return GeoRegion.GetShared(land);
            }
            catch { }

            return null;
        }

        /// <summary>王国首都所在大区的 id（找不到返回 -1）。</summary>
        private static int AreaIdOfCapital(Kingdom pKingdom, List<GeoRegion.Area> pAreas)
        {
            try
            {
                City cap = pKingdom.capital;
                if (cap == null) return -1;

                WorldTile tile = cap.getTile();
                if (tile == null) return -1;

                GeoRegion.Area area = GeoRegion.FindAreaOf(pAreas, tile);
                if (area == null) return -1;

                // 碎片归宿主
                if (area.isFragment)
                {
                    if (area.owner == null) return -1;
                    area = area.owner;
                }

                return area.id;
            }
            catch
            {
                return -1;
            }
        }

        private static Kingdom FindKingdom(long pId)
        {
            try
            {
                if (World.world == null || World.world.kingdoms == null) return null;
                return World.world.kingdoms.get(pId);
            }
            catch { return null; }
        }
    }
}
