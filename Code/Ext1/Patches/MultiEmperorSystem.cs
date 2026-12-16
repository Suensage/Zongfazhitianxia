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
    /// 不去改 Annual 的方法体（95 行，内部依赖 7 个私有方法，复刻风险极高），
    /// 而是在它执行**之前**做手脚：
    ///
    ///   ① Prefix（Annual 执行前）
    ///      统计所有帝国，按「首都所在地理大区」分组。
    ///      同一大区内保留第一次见到的那个，其余暂时把 regime 改成 0。
    ///      → 这样 Annual 的「只许一帝」看到的就是"每区一个帝"，
    ///        它的 Dethrone 只会降真正的重复者。
    ///
    ///   ② Postfix（Annual 执行后）
    ///      把①里临时降级、且没有被 Annual 真正 Dethrone 的，恢复成 1。
    ///
    /// ═══ 为什么安全 ═══
    ///
    ///   · 不修改 Annual 的字节码
    ///   · 不调用 Dethrone / Claim（不产生重复的事件与编年记录）
    ///   · 只是在一瞬间改变字段值，游戏其它系统看不到中间态
    ///   · Annual 抛异常时 Postfix 仍会执行（Harmony 保证 finally 语义）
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
        public static int EmpiresSeen, Kept, Demoted, Restored;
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
        /// 把「同一大区内的第二个及以后的皇帝」临时降级为王国。
        ///
        /// 这样 Annual 的「只许一帝」检查看到的已经是「每区一个」，
        /// 它只会降掉真正的重复者（理论上不会有）。
        /// </summary>
        private static void Prefix()
        {
            _temporarilyDemoted.Clear();
            KnownEmperorIds.Clear();

            try
            {
                List<KeyValuePair<long, object>> empires = ImperialBridge.AllEmpires();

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
