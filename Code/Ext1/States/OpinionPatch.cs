using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 需求18：好感度系统的「原版事件」接线。
    ///
    /// 只做事件记录（不改原版 AI）：
    ///   · 宣战  → Δ −20
    ///   · 停战  → Δ +10
    ///   · 结盟  → Δ +20
    ///   · 同盟破裂 → Δ −25
    ///
    /// （劫掠的 −25 由将来的劫掠系统调用 OpinionSystem.AddDelta 即可。）
    /// ═══
    /// </summary>
    internal static class OpinionPatch
    {
        private static bool _patched;

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ① 宣战
            try
            {
                MethodInfo m = typeof(DiplomacyManager).GetMethod("startWar",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(OpinionPatch), nameof(OnWarStart)));
                    ExtLog.Info("OpinionPatch: 已挂 DiplomacyManager.startWar（宣战 → 好感 −20）");
                }
                else ExtLog.Warn("OpinionPatch: 未找到 DiplomacyManager.startWar");
            }
            catch (Exception e) { ExtLog.Warn("OpinionPatch: startWar 挂载失败 " + e.Message); }

            // ② 停战
            try
            {
                MethodInfo m = typeof(WarManager).GetMethod("endWar",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(OpinionPatch), nameof(OnWarEnd)));
                    ExtLog.Info("OpinionPatch: 已挂 WarManager.endWar（停战 → 好感 +10）");
                }
                else ExtLog.Warn("OpinionPatch: 未找到 WarManager.endWar");
            }
            catch (Exception e) { ExtLog.Warn("OpinionPatch: endWar 挂载失败 " + e.Message); }

            // ③ 结盟（newAlliance / forceAlliance）
            try
            {
                MethodInfo m1 = typeof(AllianceManager).GetMethod("newAlliance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m1 != null)
                {
                    pHarmony.Patch(m1, postfix: new HarmonyMethod(typeof(OpinionPatch), nameof(OnAllianceNew)));
                    ExtLog.Info("OpinionPatch: 已挂 AllianceManager.newAlliance（结盟 → 好感 +20）");
                }
                else ExtLog.Warn("OpinionPatch: 未找到 AllianceManager.newAlliance");

                MethodInfo m2 = typeof(AllianceManager).GetMethod("forceAlliance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m2 != null)
                {
                    pHarmony.Patch(m2, postfix: new HarmonyMethod(typeof(OpinionPatch), nameof(OnAllianceForce)));
                    ExtLog.Info("OpinionPatch: 已挂 AllianceManager.forceAlliance（结盟 → 好感 +20）");
                }
                else ExtLog.Warn("OpinionPatch: 未找到 AllianceManager.forceAlliance");
            }
            catch (Exception e) { ExtLog.Warn("OpinionPatch: 结盟挂载失败 " + e.Message); }

            // ④ 同盟破裂
            try
            {
                MethodInfo m = typeof(AllianceManager).GetMethod("dissolveAlliance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(OpinionPatch), nameof(OnAllianceDissolve)));
                    ExtLog.Info("OpinionPatch: 已挂 AllianceManager.dissolveAlliance（同盟破裂 → 好感 −25）");
                }
                else ExtLog.Warn("OpinionPatch: 未找到 AllianceManager.dissolveAlliance");
            }
            catch (Exception e) { ExtLog.Warn("OpinionPatch: dissolveAlliance 挂载失败 " + e.Message); }

            _patched = true;
        }

        // ═══════════ ① 宣战 ═══════════

        private static void OnWarStart(Kingdom __0, Kingdom __1, War __result)
        {
            try
            {
                if (!OpinionSystem.Enabled || __result == null) return;
                if (__0 == null || __1 == null) return;

                OpinionSystem.AddDelta(__0, __1, OpinionSystem.DELTA_WAR, "宣战");
                try { AllianceStability.NoteWar(__0, __1); } catch { }
            }
            catch { }
        }

        // ═══════════ ② 停战 ═══════════

        private static void OnWarEnd(War __0)
        {
            try
            {
                if (!OpinionSystem.Enabled || __0 == null) return;

                var attackers = new List<Kingdom>();
                var defenders = new List<Kingdom>();

                // 2026-12-15 修：getAll* 含「已亡/离战」王国 → 死国不该记关系（会触发原版重算 NRE、刷「停战」假日志）
                try { foreach (Kingdom k in __0.getAllAttackers()) if (k != null && k.exists && k.isAlive() && !k.isRekt()) attackers.Add(k); } catch { }
                try { foreach (Kingdom k in __0.getAllDefenders()) if (k != null && k.exists && k.isAlive() && !k.isRekt()) defenders.Add(k); } catch { }

                for (int i = 0; i < attackers.Count; i++)
                {
                    for (int j = 0; j < defenders.Count; j++)
                    {
                        Kingdom a = attackers[i];
                        Kingdom b = defenders[j];
                        if (a == null || b == null || a == b) continue;
                        OpinionSystem.AddDelta(a, b, OpinionSystem.DELTA_PEACE, "停战");
                    }
                }
            }
            catch { }
        }

        // ═══════════ ③ 结盟 ═══════════

        private static void OnAllianceNew(Kingdom __0, Kingdom __1, Alliance __result)
        {
            try
            {
                if (!OpinionSystem.Enabled || __result == null) return;
                if (__0 == null || __1 == null) return;

                OpinionSystem.AddDelta(__0, __1, OpinionSystem.DELTA_ALLY, "结盟");
            }
            catch { }
        }

        private static void OnAllianceForce(Kingdom __0, Kingdom __1, bool __result)
        {
            try
            {
                if (!OpinionSystem.Enabled || !__result) return;
                if (__0 == null || __1 == null) return;

                OpinionSystem.AddDelta(__0, __1, OpinionSystem.DELTA_ALLY, "结盟");
            }
            catch { }
        }

        // ═══════════ ④ 同盟破裂 ═══════════

        private static void OnAllianceDissolve(Alliance __0)
        {
            try
            {
                if (!OpinionSystem.Enabled || __0 == null) return;
                if (__0.kingdoms_list == null) return;

                var ks = __0.kingdoms_list;
                for (int i = 0; i < ks.Count; i++)
                {
                    for (int j = i + 1; j < ks.Count; j++)
                    {
                        Kingdom a = ks[i];
                        Kingdom b = ks[j];
                        if (a == null || b == null || a == b) continue;
                        OpinionSystem.AddDelta(a, b, OpinionSystem.DELTA_ALLY_BREAK, "同盟破裂");
                    }
                }
            }
            catch { }
        }
    }
}
