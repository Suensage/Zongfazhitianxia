using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 需求2：按城市档位调整调兵能力。
    ///
    /// ═══ 用户确认的规则 ═══
    ///
    ///   ① 军队规模倍率
    ///        直属 1.0 / 藩属 0.75 / 羁縻 0.3
    ///
    ///   ② 羁縻地区的调兵成功率
    ///        (85 + 归化度) / 100
    ///
    /// ═══ 「调兵成功率」的落点 ═══
    ///
    /// 游戏的征召链路（反编译确认）：
    ///
    ///     City.setCitizenJob(Actor)
    ///       └─ if (各种前置条件都满足)
    ///              └─ City.tryToMakeWarrior(Actor)   ← 返回 bool，真正的「尝试」
    ///                     ├─ checkCanMakeWarrior()    ← 上限/性别/文化检查
    ///                     └─ makeWarrior()            ← 成功则转职
    ///
    /// 所以「调兵成功率」挂在 **tryToMakeWarrior** 上：
    ///   · 它本身就有「尝试」语义
    ///   · 返回 bool，失败时城市会保持该公民的原职业（下次再试）
    ///   · 不会破坏任何前置条件检查
    ///
    /// 概率：p = clamp((85 + 归化度) / 100, 0, 1)
    ///   归化度 +10 → 95%
    ///   归化度 0   → 85%
    ///   归化度 -50 → 35%
    ///   归化度 -85 或更低 → 0%（永远征不到兵）
    ///
    /// ═══ 为什么不挂在 isOkToSendArmy ═══
    ///
    /// isOkToSendArmy 是「军队够不够格出征」的判断，
    /// 被 CityBehCheckAttackZone.execute 每 tick 调用。
    /// 把概率判定放那里 = 每个 tick 都可能拒绝 → 只是延迟出兵，不是成功率。
    /// ═══
    /// </summary>
    internal static class CityArmySystem
    {
        private static bool _patched;

        // ═══════════ 参数 ═══════════

        /// <summary>各档位的军队规模倍率（用户指定 1 / 0.75 / 0.3）。</summary>
        public static float ArmyScale(CityTier pTier)
        {
            switch (pTier)
            {
                case CityTier.Direct: return 1.0f;
                case CityTier.Jimi: return 0.3f;
                default: return 0.75f;
            }
        }

        /// <summary>羁縻地区的调兵成功率基数（用户指定 85）。</summary>
        public const float JIMI_BASE_RATE = 85f;

        // ═══════════ 诊断 ═══════════

        public static int ScaleChecks, ScaleApplied;
        public static int RollChecks, RollBlocked;

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ── 补丁①：军队规模上限 ──
            try
            {
                MethodInfo m = typeof(City).GetMethod("getMaxWarriors",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m,
                        postfix: new HarmonyMethod(typeof(CityArmySystem), nameof(MaxWarriorsPostfix)));
                    ExtLog.Info("CityArmy: 已挂 City.getMaxWarriors（军队规模按档位）");
                }
                else ExtLog.Warn("CityArmy: 未找到 getMaxWarriors");
            }
            catch (Exception e) { ExtLog.Warn("CityArmy: getMaxWarriors 挂载失败 " + e.Message); }

            // ── 补丁②：羁縻征召成功率 ──
            try
            {
                MethodInfo m = typeof(City).GetMethod("tryToMakeWarrior",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m,
                        prefix: new HarmonyMethod(typeof(CityArmySystem), nameof(TryMakeWarriorPrefix)));
                    ExtLog.Info("CityArmy: 已挂 City.tryToMakeWarrior（羁縻征召概率）");
                }
                else ExtLog.Warn("CityArmy: 未找到 tryToMakeWarrior");
            }
            catch (Exception e) { ExtLog.Warn("CityArmy: tryToMakeWarrior 挂载失败 " + e.Message); }

            _patched = true;
        }

        // ═══════════ 补丁①：军队规模 ═══════════

        /// <summary>
        /// City.getMaxWarriors() 的 Postfix：按档位缩放军队人数上限。
        ///
        /// 注意：getMaxWarriors 被三处调用
        ///   · isOkToSendArmy  （出征判定：军队达上限 70% 才出）
        ///   · isArmyFull      （满员判定）
        ///   · checkCanMakeWarrior（征召判定）
        /// 缩放后三者都自动生效。
        /// </summary>
        private static void MaxWarriorsPostfix(City __instance, ref int __result)
        {
            try
            {
                if (__instance == null) return;
                if (__result <= 0) return;

                ScaleChecks++;

                CityTier tier = CityNaturalization.GetTier(__instance);
                if (tier == CityTier.Direct) return;   // 直属满编，不动

                float scale = ArmyScale(tier);
                int scaled = Mathf.Max(0, Mathf.RoundToInt(__result * scale));

                if (scaled != __result)
                {
                    __result = scaled;
                    ScaleApplied++;
                }
            }
            catch { }
        }

        // ═══════════ 补丁②：羁縻征召概率 ═══════════

        /// <summary>
        /// City.tryToMakeWarrior(Actor) 的 Prefix。
        ///
        /// 仅对**羁縻**城市生效，按 (85 + 归化度)/100 的概率决定这次征召是否成功。
        ///
        /// 返回 false 跳过原方法 → 该公民保持原职业，下次 setCitizenJob 再试。
        /// </summary>
        private static bool TryMakeWarriorPrefix(City __instance, Actor __0, ref bool __result)
        {
            try
            {
                if (__instance == null) return true;

                CityTier tier = CityNaturalization.GetTier(__instance);
                if (tier != CityTier.Jimi) return true;   // 只处理羁縻

                RollChecks++;

                int nat = CityNaturalization.GetNaturalization(__instance);
                float p = (JIMI_BASE_RATE + nat) / 100f;
                p = Mathf.Clamp01(p);

                // 概率通过 → 走原逻辑
                if (UnityEngine.Random.value <= p) return true;

                // 失败 → 不征召，返回 false
                __result = false;
                RollBlocked++;

                if (RollBlocked <= 5 || RollBlocked % 200 == 0)
                {
                    ExtLog.Info($"CityArmy: {__instance.name}（羁縻）征召失败 " +
                                $"归化度 {nat} → 成功率 {p:P0}（累计阻挡 {RollBlocked} 次）");
                }

                return false;
            }
            catch
            {
                return true;   // 出错就走原逻辑
            }
        }

        // ═══════════ 查询 ═══════════

        /// <summary>计算某城当前的调兵成功率（供 UI 显示）。</summary>
        public static float GetConscriptionRate(City pCity)
        {
            if (pCity == null) return 1f;

            CityTier tier = CityNaturalization.GetTier(pCity);
            if (tier != CityTier.Jimi) return 1f;

            int nat = CityNaturalization.GetNaturalization(pCity);
            return Mathf.Clamp01((JIMI_BASE_RATE + nat) / 100f);
        }

        /// <summary>取某城的军队规模倍率（供 UI 显示）。</summary>
        public static float GetArmyScale(City pCity)
        {
            if (pCity == null) return 1f;
            return ArmyScale(CityNaturalization.GetTier(pCity));
        }

        public static void Reset()
        {
            ScaleChecks = ScaleApplied = 0;
            RollChecks = RollBlocked = 0;
        }
    }
}
