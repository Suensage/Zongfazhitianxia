using System;
using System.Reflection;
using HarmonyLib;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 需求16：畜牧系统的 Harmony 挂载层。
    ///
    /// ═══ 四个补丁 ═══
    ///
    ///   ① Actor.checkDeath Prefix —— 打猎捕获 25%
    ///        野生动物被打死（checkDeath 触发）时，若攻击者属于某城市，
    ///        25% 概率改为「捕获」：不走原版死亡流程，动物回血、归入攻击者城市。
    ///   ② Actor.isTargetOkToAttack Prefix —— 猎人不把牲畜当目标
    ///        否则捕获后猎人还会继续追打这只动物。
    ///   ③ Actor.getMaturationTimeSeconds Postfix —— 孕期/产卵期减半
    ///   ④ Actor.addAfterglowStatus Prefix —— 繁殖冷却减半
    ///        ③④ 合起来：畜养牲畜的繁殖周期 ≈ 野生的一半 → 生育率 ×2。
    ///
    /// ═══ 关于 ③④ 的「二倍生育率」 ═══
    ///
    ///   原版繁殖周期 ≈ afterglow（months_breeding_timeout × 5 秒）
    ///                + 孕期/产卵（getMaturationTimeSeconds）
    ///   两段都砍半 → 周期减半 → 单位时间生育次数翻倍。
    /// ═══
    /// </summary>
    internal static class LivestockPatch
    {
        /// <summary>畜养牲畜的生育周期倍率（0.5 = 周期减半 = 生育率 ×2）。
        /// 2026-12-16 晚：孕期再减半（getMaturationTimeSeconds ×0.25，羊孕期约 ~2 年）；
        ///   繁殖冷却仍 ×0.5（addAfterglowStatus）。出生率原来 ~2/年抵不过出栏+自然死。</summary>
        public const float LIVESTOCK_BREED_CYCLE = 0.5f;
        /// <summary>孕期倍率（2026-12-16 晚：0.5 → 0.25）。</summary>
        public const float LIVESTOCK_GESTATION_RATIO = 0.25f;

        private static bool _patched;

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ① 打猎捕获
            try
            {
                MethodInfo m = typeof(Actor).GetMethod("checkDeath",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(LivestockPatch), nameof(CheckDeathPrefix)));
                    ExtLog.Info($"LivestockPatch: 已挂 Actor.checkDeath（打猎 {LivestockSystem.CAPTURE_CHANCE * 100f:0}% 捕获）");
                }
                else ExtLog.Warn("LivestockPatch: 未找到 Actor.checkDeath");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: checkDeath 挂载失败 " + e.Message); }

            // ② 猎人不打牲畜
            try
            {
                MethodInfo m = typeof(Actor).GetMethod("isTargetOkToAttack",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(LivestockPatch), nameof(TargetOkPrefix)));
                    ExtLog.Info("LivestockPatch: 已挂 Actor.isTargetOkToAttack（猎人不再以牲畜为目标）");
                }
                else ExtLog.Warn("LivestockPatch: 未找到 Actor.isTargetOkToAttack");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: isTargetOkToAttack 挂载失败 " + e.Message); }

            // ③ 孕期/产卵期减半
            try
            {
                MethodInfo m = typeof(Actor).GetMethod("getMaturationTimeSeconds",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(LivestockPatch), nameof(MaturationPostfix)));
                    ExtLog.Info("LivestockPatch: 已挂 Actor.getMaturationTimeSeconds（牲畜孕期 ×0.5）");
                }
                else ExtLog.Warn("LivestockPatch: 未找到 Actor.getMaturationTimeSeconds");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: getMaturationTimeSeconds 挂载失败 " + e.Message); }

            // ④ 繁殖冷却减半
            try
            {
                MethodInfo m = typeof(Actor).GetMethod("addAfterglowStatus",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(LivestockPatch), nameof(AfterglowPrefix)));
                    ExtLog.Info("LivestockPatch: 已挂 Actor.addAfterglowStatus（牲畜繁殖冷却 ×0.5）");
                }
                else ExtLog.Warn("LivestockPatch: 未找到 Actor.addAfterglowStatus");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: addAfterglowStatus 挂载失败 " + e.Message); }

            // ⑤ 幼崽继承牲畜归属
            try
            {
                // makeBaby 是静态方法（之前只查 Instance → 找不到）
                MethodInfo m = typeof(BabyMaker).GetMethod("makeBaby",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(LivestockPatch), nameof(MakeBabyPostfix)));
                    ExtLog.Info("LivestockPatch: 已挂 BabyMaker.makeBaby（牲畜幼崽继承归属）");
                }
                else ExtLog.Warn("LivestockPatch: 未找到 BabyMaker.makeBaby");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: makeBaby 挂载失败 " + e.Message); }

            // ⑦ 私密繁殖地：原版要求「所在 chunk 单位数 < animal_breeding_close_units_limit(4)」
            //    → 牲畜圈在城里（居民密集）永远不满足 → 不繁殖。改为按「同城同物种 < HERD_SOFT_CAP」。
            try
            {
                MethodInfo m = typeof(Actor).GetMethod("isPlacePrivateForBreeding",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(LivestockPatch), nameof(PrivateBreedingPrefix)));
                    ExtLog.Info("LivestockPatch: 已挂 Actor.isPlacePrivateForBreeding（牲畜：同城同物种 < 软上限即可繁殖）");
                }
                else ExtLog.Warn("LivestockPatch: 未找到 Actor.isPlacePrivateForBreeding");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: isPlacePrivateForBreeding 挂载失败 " + e.Message); }

            // ⑧ 吃草效率：牲畜吃草 nutrition ×3（2026-12-16 用户定 —— 一块草提供更多营养）
            try
            {
                MethodInfo m = typeof(Actor).GetMethod("addNutritionFromEating",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(LivestockPatch), nameof(NutritionFromEatingPrefix)));
                    ExtLog.Info($"LivestockPatch: 已挂 Actor.addNutritionFromEating（牲畜吃草营养 ×{LivestockSystem.GRAZE_NUTRITION_MULTIPLIER:0.#}）");
                }
                else ExtLog.Warn("LivestockPatch: 未找到 Actor.addNutritionFromEating");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: addNutritionFromEating 挂载失败 " + e.Message); }

            // ⑨ 营养衰减减半 & 不饿死（2026-12-16 晚）
            //   用户反馈「牲畜还是容易死光」：小城草少 → 营养长期 <50 → 饿到 0 后每 15 秒掉 5% 血 → 饿死。
            //   牲畜改为：营养只扣一半（metabolicRate/2），且跳过原版 starving 掉血逻辑 → 不会饿死。
            try
            {
                MethodInfo m = typeof(Actor).GetMethod("updateNutritionDecay",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(LivestockPatch), nameof(NutritionDecayPrefix)));
                    ExtLog.Info("LivestockPatch: 已挂 Actor.updateNutritionDecay（牲畜：营养衰减减半、不饿死）");
                }
                else ExtLog.Warn("LivestockPatch: 未找到 Actor.updateNutritionDecay");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: updateNutritionDecay 挂载失败 " + e.Message); }

            // ⑩ 繁殖漏斗诊断（2026-12-16 晚，分项挂载，逐项报日志）
            try
            {
                MethodInfo mSetTask = typeof(Actor).GetMethod("setTask",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new Type[] { typeof(string), typeof(bool), typeof(bool), typeof(bool) }, null);
                if (mSetTask != null)
                {
                    pHarmony.Patch(mSetTask, prefix: new HarmonyMethod(typeof(LivestockPatch), nameof(SetTaskPrefix)));
                    ExtLog.Info("LivestockPatch: 漏斗 1/5 setTask OK（交配启动）");
                }
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: 漏斗 1/5 setTask 失败 " + e.Message); }

            try
            {
                Type tBreed = typeof(ai.behaviours.BehAnimalBreedingTime);
                MethodInfo mBreed = tBreed != null ? tBreed.GetMethod("execute",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new Type[] { typeof(Actor) }, null) : null;
                if (mBreed != null)
                {
                    pHarmony.Patch(mBreed, prefix: new HarmonyMethod(typeof(LivestockPatch), nameof(MatingActPrefix)));
                    ExtLog.Info("LivestockPatch: 漏斗 2/5 BehAnimalBreedingTime OK（交配动作）");
                }
                else ExtLog.Warn("LivestockPatch: 漏斗 2/5 未找到 BehAnimalBreedingTime.execute");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: 漏斗 2/5 BehAnimalBreedingTime 失败 " + e.Message); }

            try
            {
                Type tBabies = typeof(ai.behaviours.BehCheckForBabiesFromSexualReproduction);
                MethodInfo mCheck = tBabies != null ? tBabies.GetMethod("checkForBabies",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new Type[] { typeof(Actor), typeof(Actor) }, null) : null;
                if (mCheck != null)
                {
                    pHarmony.Patch(mCheck, postfix: new HarmonyMethod(typeof(LivestockPatch), nameof(BabyCheckPostfix)));
                    ExtLog.Info("LivestockPatch: 漏斗 3/5 checkForBabies OK（受孕检查）");
                }
                else ExtLog.Warn("LivestockPatch: 漏斗 3/5 未找到 checkForBabies");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: 漏斗 3/5 checkForBabies 失败 " + e.Message); }

            try
            {
                MethodInfo mStatus = typeof(BaseSimObject).GetMethod("addStatusEffect",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new Type[] { typeof(string), typeof(float), typeof(bool) }, null);
                if (mStatus != null)
                {
                    pHarmony.Patch(mStatus, prefix: new HarmonyMethod(typeof(LivestockPatch), nameof(AddStatusPrefix)));
                    ExtLog.Info("LivestockPatch: 漏斗 4/5 addStatusEffect OK（受孕）");
                }
                else ExtLog.Warn("LivestockPatch: 漏斗 4/5 未找到 addStatusEffect");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: 漏斗 4/5 addStatusEffect 失败 " + e.Message); }

            // ⑪ 孩子上限放行（2026-12-16 晚）
            //   羊原版 offspring=2 → 每对生 2 个后 hasReachedOffspringLimit=true → 永久停生；
            //   149 年局人工配种在年 56 后停（人工 88 定格、出生 52 定格）即因 雌性 生满 2 个。
            //   牲畜改为不受原版孩子上限约束，统一由我们的「每城同物种 < HERD_SOFT_CAP(20)」控制。
            try
            {
                MethodInfo m = typeof(Actor).GetMethod("hasReachedOffspringLimit",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(LivestockPatch), nameof(OffspringLimitPrefix)));
                    ExtLog.Info("LivestockPatch: 已挂 Actor.hasReachedOffspringLimit（牲畜不受 offspring=2 上限，改由软上限 20 控）");
                }
                else ExtLog.Warn("LivestockPatch: 未找到 Actor.hasReachedOffspringLimit");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: hasReachedOffspringLimit 挂载失败 " + e.Message); }

            // ⑥ 牲畜不会溺水（海洋伤害豁免）
            try
            {
                MethodInfo m = typeof(Actor).GetMethod("isDamagedByOcean",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(LivestockPatch), nameof(OceanDamagePrefix)));
                    ExtLog.Info("LivestockPatch: 已挂 Actor.isDamagedByOcean（牲畜不会溺水）");
                }
                else ExtLog.Warn("LivestockPatch: 未找到 Actor.isDamagedByOcean");
            }
            catch (Exception e) { ExtLog.Warn("LivestockPatch: isDamagedByOcean 挂载失败 " + e.Message); }

            _patched = true;
        }

        // ═══════════ ⑪ 孩子上限放行（2026-12-16 晚）═══════════

        /// <summary>牲畜不按原版 offspring=2 停生（由 LivestockSystem 的每城软上限 20 控群规模）。</summary>
        private static bool OffspringLimitPrefix(Actor __instance, ref bool __result)
        {
            try
            {
                if (!LivestockSystem.Enabled || __instance == null) return true;
                if (!LivestockSystem.IsLivestock(__instance)) return true;
                __result = false;
                return false;
            }
            catch { return true; }
        }

        // ═══════════ ⑩ 繁殖漏斗钩子（2026-12-16 晚）═══════════

        private static bool SetTaskPrefix(Actor __instance, string __0)
        {
            try
            {
                if (LivestockSystem.Enabled && __instance != null && __0 == "sexual_reproduction_outside"
                    && LivestockSystem.IsLivestock(__instance))
                {
                    LivestockSystem.NoteMateStart();
                }
            }
            catch { }
            return true;
        }

        private static bool MatingActPrefix(Actor __1)
        {
            try
            {
                if (!LivestockSystem.Enabled || __1 == null) return true;
                if (!LivestockSystem.IsLivestock(__1)) return true;
                Actor tb = null;
                try { BaseSimObject bst = __1.beh_actor_target; if (bst != null) tb = bst.a; } catch { }
                WorldTile ta = null, tbt = null;
                try { ta = __1.current_tile; if (tb != null) tbt = tb.current_tile; } catch { }
                if (ta != null && tbt != null && Toolbox.DistTile(ta, tbt) <= 1f)
                    LivestockSystem.NoteMatingAct();
            }
            catch { }
            return true;
        }

        private static void BabyCheckPostfix(Actor __1, Actor __2)
        {
            try
            {
                if (!LivestockSystem.Enabled || __1 == null) return;
                if (!LivestockSystem.IsLivestock(__1)) return;
                LivestockSystem.NoteBabyCheck();
            }
            catch { }
        }

        private static bool AddStatusPrefix(BaseSimObject __instance, string __0)
        {
            try
            {
                if (!LivestockSystem.Enabled || __instance == null || __0 != "pregnant") return true;
                Actor a = __instance as Actor;
                if (a != null && LivestockSystem.IsLivestock(a)) LivestockSystem.NotePregnancy();
            }
            catch { }
            return true;
        }

        // ═══════════ ⑨ 营养衰减减半 / 不饿死（2026-12-16 晚）═══════════

        /// <summary>
        /// 2026-12-16 晚：牲畜营养衰减减半（metabolicRate/2），并且不走原版后续的 starving 掉血逻辑。
        /// 原因：小城草少 → 营养 0 → 原版每 15 秒掉 5% 最大生命 → 饿死；用户反馈「容易死光」。
        /// </summary>
        private static bool NutritionDecayPrefix(Actor __instance)
        {
            try
            {
                if (!LivestockSystem.Enabled || __instance == null) return true;
                if (!LivestockSystem.IsLivestock(__instance)) return true;

                int rate = 2;
                try { if (__instance.subspecies != null) rate = __instance.subspecies.getMetabolicRate(); } catch { }
                int loss = rate / 2;
                if (loss < 1) loss = 1;
                try { __instance.decreaseNutrition(loss); } catch { }
                return false;   // 跳过原版：不按全额扣、不触发 starving 伤害
            }
            catch { return true; }
        }

        // ═══════════ ⑧ 吃草效率（牲畜营养 ×3）═══════════

        /// <summary>
        /// 2026-12-16 晚（用户定）：一块草提供更多营养 —— 原版 `Actor.consumeTopTile` 按
        /// `TileTypeBase.nutrition`（草=30）调 `addNutritionFromEating(30,false,true)`；
        /// 这里对牲畜把摄入量 × GRAZE_NUTRITION_MULTIPLIER(3) → 30→90（产仔门槛 50）。
        /// 只放大不缩小；其他动物/居民不受影响。
        /// </summary>
        private static bool NutritionFromEatingPrefix(Actor __instance, ref int __0)
        {
            try
            {
                if (!LivestockSystem.Enabled || __instance == null) return true;
                if (!LivestockSystem.IsLivestock(__instance)) return true;
                if (__0 <= 0) return true;
                int boosted = (int)(__0 * LivestockSystem.GRAZE_NUTRITION_MULTIPLIER);
                if (boosted > __0) __0 = boosted;
            }
            catch { }
            return true;
        }

        // ═══════════ ⑦ 私密繁殖地（牲畜放行）═══════════

        /// <summary>
        /// 2026-12-16 晚：原版 `Actor.isPlacePrivateForBreeding` 对无城动物要求
        ///   `animal_breeding_close_units_limit(默认 4) > countUnitsInChunk(当前格)` —— 城里居民密集永远不满足，
        ///   导致圈养牲畜永不繁殖（日志：152 年 8 群 6 头全数老死归零）。牲畜改按「同城同物种 < 软上限 20」。
        /// </summary>
        private static bool PrivateBreedingPrefix(Actor __instance, ref bool __result)
        {
            try
            {
                if (!LivestockSystem.Enabled || __instance == null) return true;
                if (!LivestockSystem.IsLivestock(__instance)) return true;

                City owner = LivestockSystem.GetOwnerCity(__instance);
                if (owner == null) return true;
                string sp = __instance.asset != null ? __instance.asset.id : null;
                if (string.IsNullOrEmpty(sp)) return true;

                int n = LivestockSystem.CountSameSpeciesInCity(owner, sp);
                __result = n < LivestockSystem.HERD_SOFT_CAP;
                return false;
            }
            catch { return true; }
        }

        // ═══════════ ⑥ 牲畜不会溺水 ═══════════

        /// <summary>
        /// 原版 `u5_curTileAction` 里：站在海洋格 &amp;&amp; isDamagedByOcean() → 持续受溺水伤害。
        /// 牲畜由城市照管（且被领地约束限制在城市周围），这里直接豁免海洋伤害。
        /// 同时 LivestockSystem.Tick 会把落水的牲畜拉回城里陆地。
        /// </summary>
        private static bool OceanDamagePrefix(Actor __instance, ref bool __result)
        {
            try
            {
                if (!LivestockSystem.Enabled) return true;
                if (__instance != null && LivestockSystem.IsLivestock(__instance))
                {
                    __result = false;
                    return false;
                }
            }
            catch { }

            return true;
        }

        // ═══════════ ⑤ 幼崽继承归属 ═══════════

        /// <summary>
        /// makeBaby(pParent1, pParent2, ...) → 幼崽。
        /// 父母任意一方是本城牲畜 → 幼崽也归入该城牲畜。
        /// </summary>
        private static void MakeBabyPostfix(Actor __result, Actor __0, Actor __1)
        {
            try
            {
                if (__result == null || !LivestockSystem.Enabled) return;

                City owner = null;

                if (__0 != null && LivestockSystem.IsLivestock(__0)) owner = LivestockSystem.GetOwnerCity(__0);
                if (owner == null && __1 != null && LivestockSystem.IsLivestock(__1)) owner = LivestockSystem.GetOwnerCity(__1);

                if (owner != null)
                {
                    LivestockSystem.SetOwner(__result, owner);
                    LivestockSystem.NoteBirth();
                }
            }
            catch { }
        }

        // ═══════════ ① 打猎捕获 ═══════════

        private static bool CheckDeathPrefix(Actor __instance)
        {
            try
            {
                if (!LivestockSystem.Enabled || __instance == null) return true;

                // 只处理「被攻击打死」：没有攻击者 → 让原版处理（饿死/老死等）
                BaseSimObject attackedBy = __instance.attackedBy;
                if (attackedBy == null)
                {
                    // 2026-12-16 晚：牲畜自然死亡诊断（营养/年龄/是否饥饿）
                    try
                    {
                        if (LivestockSystem.IsLivestock(__instance))
                        {
                            City dc = LivestockSystem.GetOwnerCity(__instance);
                            int nut = 0, age = 0; bool starv = false;
                            try { nut = __instance.getNutrition(); age = __instance.getAge(); starv = __instance.isStarving(); } catch { }
                            LivestockSystem.NoteDeath(__instance.asset != null ? __instance.asset.id : "?",
                                dc != null ? dc.name : "-", nut, age, starv);
                        }
                    }
                    catch { }
                    return true;
                }
                if (!attackedBy.isActor()) return true;

                Actor killer = attackedBy.a;
                if (killer == null) return true;
                try { if (killer.isRekt()) return true; } catch { }

                // 25% 概率改为捕获；成功则跳过原版死亡流程
                if (LivestockSystem.TryCapture(__instance, killer)) return false;
            }
            catch { }

            return true;
        }

        // ═══════════ ② 猎人不把牲畜当目标 ═══════════

        /// <summary>isTargetOkToAttack(Actor pTarget) —— 实例方法，pTarget 是 __0。</summary>
        private static bool TargetOkPrefix(Actor __instance, Actor __0, ref bool __result)
        {
            try
            {
                if (!LivestockSystem.Enabled) return true;
                if (__0 != null && LivestockSystem.IsLivestock(__0))
                {
                    __result = false;
                    return false;
                }
            }
            catch { }

            return true;
        }

        // ═══════════ ③ 孕期减半 ═══════════

        private static void MaturationPostfix(Actor __instance, ref float __result)
        {
            try
            {
                if (!LivestockSystem.Enabled || __instance == null) return;
                if (LivestockSystem.IsLivestock(__instance))
                    __result *= LIVESTOCK_GESTATION_RATIO;
            }
            catch { }
        }

        // ═══════════ ④ 繁殖冷却减半 ═══════════

        private static bool AfterglowPrefix(Actor __instance)
        {
            try
            {
                if (!LivestockSystem.Enabled || __instance == null) return true;
                if (!LivestockSystem.IsLivestock(__instance)) return true;
                if (__instance.asset == null) return true;

                float dur = __instance.asset.months_breeding_timeout * 5f * LIVESTOCK_BREED_CYCLE;
                __instance.addStatusEffect("afterglow", dur, true);
                return false;
            }
            catch { return true; }
        }
    }
}
