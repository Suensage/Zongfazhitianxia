using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 死国关系守卫（2026-12-16）：修「原版 DiplomacyRelation.recalculate 对已灭亡国家报 NRE」。
    ///
    /// 现象（年 316/317 的 2 次报错）：
    ///   NullReferenceException
    ///     at CoreSystemObject.getID()
    ///     at DiplomacyManager.getRelation(Kingdom, Kingdom)
    ///     at OpinionLibrary factor
    ///     at KingdomOpinion.calculate
    ///     at DiplomacyRelation.recalculate
    ///   紧跟 原版 自己 的 LogError 诊断：`86 / 13 / 2 / kingdom1 False / kingdom2 False / {"exists":false,...}`
    ///   —— 原版 recalculate 内部 catch 后打 LogError（不会崩游戏，但控制台/提示会报错）。
    ///
    /// 根因：某国被灭（data 为空 / exists=false）后，仍有调用对这对国家调 getOpinion/getRelation
    ///   （停战收尾、赔款、联盟/关系刷新等），原版 getID() 直接 NRE。
    ///
    /// 修法：统一在关系系统入口拦截——只要一方为 null / 无 data / 已不存在：
    ///   · DiplomacyRelation.recalculate   → 直接跳过（保留旧值，不抛错不 LogError）
    ///   · DiplomacyRelation.getOpinion    → 返回「安全占位意见」（两个活国之间的真实 KingdomOpinion）
    ///   · DiplomacyManager.getOpinion     → 同上
    ///   · DiplomacyManager.getRelation    → 返回「安全占位关系」（两个活国之间的关系）
    /// 占位对象来自活国，字段齐全（results 非空），调用方只读不会 NRE。
    /// </summary>
    internal static class DeadKingdomGuard
    {
        public static bool Enabled = true;
        public static int Intercepts;

        private static bool _installed;

        public static void Reset()
        {
            Intercepts = 0;
        }

        public static void Install(Harmony pHarmony)
        {
            if (_installed) return;
            _installed = true;
            try
            {
                // ① DiplomacyRelation.recalculate(Kingdom, Kingdom) —— 跳过
                MethodInfo mRec = typeof(DiplomacyRelation).GetMethod("recalculate",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (mRec != null)
                {
                    pHarmony.Patch(mRec,
                        prefix: new HarmonyMethod(typeof(DeadKingdomGuard), nameof(RecalculatePrefix)));
                }

                // ② DiplomacyRelation.getOpinion(Kingdom, Kingdom) —— 返回占位意见
                MethodInfo mRelOp = typeof(DiplomacyRelation).GetMethod("getOpinion",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
                    null, new Type[] { typeof(Kingdom), typeof(Kingdom) }, null);
                if (mRelOp != null)
                {
                    pHarmony.Patch(mRelOp,
                        prefix: new HarmonyMethod(typeof(DeadKingdomGuard), nameof(RelationOpinionPrefix)));
                }

                // ③ DiplomacyManager.getOpinion(Kingdom, Kingdom) —— 返回占位意见
                MethodInfo mOp = typeof(DiplomacyManager).GetMethod("getOpinion",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
                    null, new Type[] { typeof(Kingdom), typeof(Kingdom) }, null);
                if (mOp != null)
                {
                    pHarmony.Patch(mOp,
                        prefix: new HarmonyMethod(typeof(DeadKingdomGuard), nameof(ManagerOpinionPrefix)));
                }

                // ④ DiplomacyManager.getRelation(Kingdom, Kingdom) —— 返回占位关系
                MethodInfo mRel = typeof(DiplomacyManager).GetMethod("getRelation",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
                    null, new Type[] { typeof(Kingdom), typeof(Kingdom) }, null);
                if (mRel != null)
                {
                    pHarmony.Patch(mRel,
                        prefix: new HarmonyMethod(typeof(DeadKingdomGuard), nameof(ManagerRelationPrefix)));
                }

                ExtLog.Info($"DeadKingdomGuard: 已挂死国关系守卫（recalculate={(mRec != null)}；relation.getOpinion={(mRelOp != null)}；diplomacy.getOpinion={(mOp != null)}；getRelation={(mRel != null)}）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("DeadKingdomGuard.Install: " + e.Message);
            }
        }

        // ═══════════ 判定工具 ═══════════

        /// <summary>国家是否「已死/不可用」：null、无 data、exists=false。只读 data/exists，绝不调 getID（避免 NRE）。</summary>
        private static bool IsDead(Kingdom k)
        {
            try
            {
                if (k == null) return true;
                if (k.data == null) return true;
                if (!k.exists) return true;
                return false;
            }
            catch { return true; }
        }

        private static bool AnyDead(Kingdom a, Kingdom b)
        {
            return IsDead(a) || IsDead(b);
        }

        /// <summary>找两个活国（优先不同国；只有一个就返回它自己）。找不到返回 null。</summary>
        private static void FindAlivePair(out Kingdom a, out Kingdom b)
        {
            a = null;
            b = null;
            try
            {
                if (World.world == null || World.world.kingdoms == null) return;
                List<Kingdom> ks = World.world.kingdoms.list;
                if (ks == null) return;
                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom k = ks[i];
                    if (IsDead(k)) continue;
                    try { if (k.isRekt()) continue; } catch { }
                    if (a == null) { a = k; continue; }
                    if (b == null && k != a) { b = k; break; }
                }
                if (a != null && b == null) b = a;
            }
            catch { }
        }

        private static KingdomOpinion FallbackOpinion()
        {
            try
            {
                Kingdom a, b;
                FindAlivePair(out a, out b);
                if (a == null || b == null) return null;
                return World.world.diplomacy.getOpinion(a, b);
            }
            catch { return null; }
        }

        private static DiplomacyRelation FallbackRelation()
        {
            try
            {
                Kingdom a, b;
                FindAlivePair(out a, out b);
                if (a == null || b == null) return null;
                return World.world.diplomacy.getRelation(a, b);
            }
            catch { return null; }
        }

        // ═══════════ Harmony 前缀 ═══════════

        /// <summary>DiplomacyRelation.recalculate(Kingdom, Kingdom)：任一方已死 → 跳过（不抛错、不 LogError）。</summary>
        public static bool RecalculatePrefix(DiplomacyRelation __instance, Kingdom __0, Kingdom __1)
        {
            if (!Enabled) return true;
            try
            {
                if (__instance == null) return true;
                bool bad = AnyDead(__0, __1);
                if (!bad)
                {
                    try { bad = AnyDead(__instance.kingdom1, __instance.kingdom2); } catch { bad = true; }
                }
                if (!bad) return true;
                Intercepts++;
                return false;
            }
            catch { return false; }
        }

        /// <summary>DiplomacyRelation.getOpinion(Kingdom, Kingdom)：任一方已死 → 返回占位意见。</summary>
        public static bool RelationOpinionPrefix(Kingdom __0, Kingdom __1, ref KingdomOpinion __result)
        {
            if (!Enabled) return true;
            try
            {
                if (!AnyDead(__0, __1)) return true;
                Intercepts++;
                __result = FallbackOpinion();
                return false;
            }
            catch { __result = null; return false; }
        }

        /// <summary>DiplomacyManager.getOpinion(Kingdom, Kingdom)：任一方已死 → 返回占位意见。</summary>
        public static bool ManagerOpinionPrefix(Kingdom __0, Kingdom __1, ref KingdomOpinion __result)
        {
            if (!Enabled) return true;
            try
            {
                if (!AnyDead(__0, __1)) return true;
                Intercepts++;
                __result = FallbackOpinion();
                return false;
            }
            catch { __result = null; return false; }
        }

        /// <summary>DiplomacyManager.getRelation(Kingdom, Kingdom)：任一方已死 → 返回占位关系（不调 getID）。</summary>
        public static bool ManagerRelationPrefix(Kingdom __0, Kingdom __1, ref DiplomacyRelation __result)
        {
            if (!Enabled) return true;
            try
            {
                if (!AnyDead(__0, __1)) return true;
                Intercepts++;
                __result = FallbackRelation();
                return false;
            }
            catch { __result = null; return false; }
        }
    }
}
