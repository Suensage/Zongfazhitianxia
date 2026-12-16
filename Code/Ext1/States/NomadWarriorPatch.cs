using System;
using System.Reflection;
using HarmonyLib;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 需求15 / 第三批 C1：游牧国家的兵源强化（方案①）。
    ///
    /// 用户选定：直接提高 `warrior_slots`，倍率 ×1.5。
    ///
    /// ═══ warrior_slots 是什么 ═══
    ///
    ///   City.updateCityStatus()
    ///     → status.warrior_slots = jobs.countCurrentJobs(attacker)   // 士兵名额
    ///     → status.warriors_current = countProfession(Warrior)       // 现役兵数
    ///
    ///   City.isArmyFull()        → warriors_current >= warrior_slots → 不能再征兵
    ///   City.getMaxWarriors()    → 直接返回 warrior_slots
    ///   City.isArmyOverLimit()   → warriors_current >  warrior_slots
    ///
    /// 所以把 warrior_slots 抬高，`isArmyFull()` 就更晚触发，
    /// 更多平民能在 `BehCityActorFindNewJob → setCitizenJob → tryToMakeWarrior`
    /// 流程里转成战士。
    ///
    /// ═══ 为什么用 Postfix ═══
    ///
    /// `updateCityStatus` 每 tick 都会重算 warrior_slots（写回原值），
    /// 必须在它算完之后再乘倍率，否则会被覆盖。
    /// ═══
    /// </summary>
    internal static class NomadWarriorPatch
    {
        /// <summary>游牧兵源倍率（C1 方案①，用户定的 1.5）。</summary>
        public const float WARRIOR_SLOTS_MULTIPLIER = 1.5f;

        /// <summary>商业国兵源倍率（需求21：用户 2026-12-15 定 → 农耕的 3 倍，原 1.2）。</summary>
        public const float COMMERCIAL_WARRIOR_SLOTS_MULTIPLIER = 3.0f;

        /// <summary>殖民地兵源倍率（需求21：农耕的 0.5 倍）。</summary>
        public const float COLONY_WARRIOR_SLOTS_MULTIPLIER = 0.5f;

        /// <summary>游牧军队补充速度倍率（用户 2026-12-14 定：1.5 倍）。
        /// 征兵冷却 _timer_warrior 的倒计时按 1.5 倍速度走（City.update 里额外多扣 0.5×deltaTime）。</summary>
        public const float WARRIOR_REPLENISH_MULTIPLIER = 1.5f;

        private static bool _patched;

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            try
            {
                MethodInfo m = typeof(City).GetMethod("updateCityStatus",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m == null)
                {
                    ExtLog.Warn("NomadWarrior: 未找到 City.updateCityStatus");
                    return;
                }

                pHarmony.Patch(m,
                    postfix: new HarmonyMethod(typeof(NomadWarriorPatch), nameof(Postfix)));

                // 征兵计时加速（军队补充速度 ×1.5）：City.update 里 _timer_warrior -= deltaTime；
                // 这里在它之前再多扣 0.5×deltaTime → 合计 1.5×。
                MethodInfo upd = typeof(City).GetMethod("update",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (upd != null)
                {
                    pHarmony.Patch(upd,
                        prefix: new HarmonyMethod(typeof(NomadWarriorPatch), nameof(UpdatePrefix)));
                    ExtLog.Info($"NomadWarrior: 已挂 City.update（游牧征兵计时 ×{WARRIOR_REPLENISH_MULTIPLIER}）");
                }
                else ExtLog.Warn("NomadWarrior: 未找到 City.update");

                _patched = true;
                ExtLog.Info($"NomadWarrior: 已挂 City.updateCityStatus（游牧 warrior_slots ×{WARRIOR_SLOTS_MULTIPLIER}）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("NomadWarrior: 挂载失败 " + e.Message);
            }
        }

        /// <summary>
        /// 游牧城市：征兵冷却 _timer_warrior 额外多扣 (倍率−1)×deltaTime，
        /// 原版 City.update 自己还会扣 1×deltaTime → 合计 1.5×（补充速度 ×1.5）。
        /// </summary>
        private static void UpdatePrefix(City __instance, float __0)
        {
            try
            {
                if (!StateKindSystem.Enabled || __instance == null) return;
                if (StateKindSystem.GetCityKind(__instance) != StateKind.Nomadic) return;
                if (__instance._timer_warrior > 0f)
                    __instance._timer_warrior -= __0 * (WARRIOR_REPLENISH_MULTIPLIER - 1f);
            }
            catch { }
        }

        private static void Postfix(City __instance)
        {
            try
            {
                if (!StateKindSystem.Enabled || __instance == null) return;

                // 需求20/21：城市级兵源倍率 —— 游牧城 1.5 / 商业国 3.0 / 殖民地 0.5 / 农耕 1.0（不变）
                StateKind cityKind = StateKindSystem.GetCityKind(__instance);
                float mult = cityKind == StateKind.Nomadic ? WARRIOR_SLOTS_MULTIPLIER
                           : cityKind == StateKind.Commercial ? COMMERCIAL_WARRIOR_SLOTS_MULTIPLIER
                           : cityKind == StateKind.Colony ? COLONY_WARRIOR_SLOTS_MULTIPLIER
                           : 0f;
                if (mult <= 0f) return;

                CityStatus st = __instance.status;
                if (st == null) return;

                int slots = st.warrior_slots;
                if (slots <= 0) return;

                // 倍率 >1 向上取整；<1（殖民地 0.5）向下取整（至少保留 1 个名额）
                int boosted;
                if (mult < 1f)
                {
                    boosted = (int)Math.Floor(slots * mult);
                    if (boosted < 1) boosted = 1;
                }
                else
                {
                    boosted = (int)Math.Floor(slots * mult + 0.5f);
                }
                if (boosted != slots) st.warrior_slots = boosted;
            }
            catch { }
        }
    }
}
