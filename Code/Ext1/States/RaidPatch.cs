using System;
using System.Reflection;
using HarmonyLib;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 需求17：劫掠系统的 Harmony 挂接层。
    ///
    ///   ① Prefix `Kingdom.isEnemy`            —— 劫掠窗口内，劫掠对彼此视为敌人（不宣战）
    ///   ② Postfix `BaseSimObject.canAttackTarget` —— 劫掠队可以攻击被掠方平民
    ///   ③ Prefix `Actor.die`                  —— 战损统计（军人/平民/太守/都尉）
    ///   ④ Prefix `Building.startDestroyBuilding` —— 房屋损毁统计
    ///   ⑤ Postfix `LoyaltyLibrary.init`       —— 「劫掠之伤」忠诚项（被掠城 −10，次年恢复）
    /// ═══
    /// </summary>
    internal static class RaidPatch
    {
        private static bool _patched;

        public const string LoyaltyAssetId = "ext1_raid_damage";
        public const string LoyaltyLocaleKey = "loyalty_ext1_raid_damage";
        public const int LOYALTY_PENALTY = -10;
        /// <summary>被掠后多少年内仍受 −10 惩罚（含当年）。</summary>
        public const int LOYALTY_YEARS = 2;

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ① 劫掠对 → 临时敌对
            try
            {
                MethodInfo m = typeof(Kingdom).GetMethod("isEnemy",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(RaidPatch), nameof(IsEnemyPrefix)));
                    ExtLog.Info("RaidPatch: 已挂 Kingdom.isEnemy（劫掠窗口内临时敌对）");
                }
                else ExtLog.Warn("RaidPatch: 未找到 Kingdom.isEnemy");
            }
            catch (Exception e) { ExtLog.Warn("RaidPatch: isEnemy 挂载失败 " + e.Message); }

            // ② 劫掠队可攻击被掠方平民
            try
            {
                MethodInfo m = typeof(BaseSimObject).GetMethod("canAttackTarget",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(RaidPatch), nameof(CanAttackPostfix)));
                    ExtLog.Info("RaidPatch: 已挂 BaseSimObject.canAttackTarget（劫掠队可打平民）");
                }
                else ExtLog.Warn("RaidPatch: 未找到 BaseSimObject.canAttackTarget");
            }
            catch (Exception e) { ExtLog.Warn("RaidPatch: canAttackTarget 挂载失败 " + e.Message); }

            // ③ 战损统计
            try
            {
                MethodInfo m = typeof(Actor).GetMethod("die",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { typeof(bool), typeof(AttackType), typeof(bool), typeof(bool) }, null);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(RaidPatch), nameof(DiePrefix)));
                    ExtLog.Info("RaidPatch: 已挂 Actor.die（战损统计）");
                }
                else ExtLog.Warn("RaidPatch: 未找到 Actor.die(bool,AttackType,bool,bool)");
            }
            catch (Exception e) { ExtLog.Warn("RaidPatch: die 挂载失败 " + e.Message); }

            // ④ 房屋损毁统计
            try
            {
                MethodInfo m = typeof(Building).GetMethod("startDestroyBuilding",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(RaidPatch), nameof(DestroyBuildingPrefix)));
                    ExtLog.Info("RaidPatch: 已挂 Building.startDestroyBuilding（房屋损毁统计）");
                }
                else ExtLog.Warn("RaidPatch: 未找到 Building.startDestroyBuilding");
            }
            catch (Exception e) { ExtLog.Warn("RaidPatch: startDestroyBuilding 挂载失败 " + e.Message); }

            // ⑤ 劫掠之伤忠诚项
            try
            {
                MethodInfo m = typeof(LoyaltyLibrary).GetMethod("init",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(RaidPatch), nameof(AfterLoyaltyInit)));
                    ExtLog.Info("RaidPatch: 已挂 LoyaltyLibrary.init（被掠城忠诚 −10）");
                }
                else ExtLog.Warn("RaidPatch: 未找到 LoyaltyLibrary.init");
            }
            catch (Exception e) { ExtLog.Warn("RaidPatch: LoyaltyLibrary.init 挂载失败 " + e.Message); }

            // ⑥ 笔刷模式下屏蔽游戏左键（防止点地图弹出国家详情/选中国家）
            try
            {
                MethodInfo m = typeof(InputHelpers).GetMethod("GetMouseButtonDown",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(RaidPatch), nameof(MouseDownPrefix)));
                    ExtLog.Info("RaidPatch: 已挂 InputHelpers.GetMouseButtonDown（笔刷模式下屏蔽游戏左键）");
                }
                else ExtLog.Warn("RaidPatch: 未找到 InputHelpers.GetMouseButtonDown");
            }
            catch (Exception e) { ExtLog.Warn("RaidPatch: GetMouseButtonDown 挂载失败 " + e.Message); }

            _patched = true;
        }

        // ═══════════ ⑥ 笔刷模式下屏蔽游戏左键 ═══════════

        /// <summary>
        /// 笔刷开着时，游戏自己对左键的读取一律返回 false：
        /// PlayerControl.updateControls 等就不会把这次点击当成「选中/打开国家详情」。
        /// 笔刷自己用 UnityEngine.Input.GetMouseButtonDown 读原始输入，不受影响。
        /// </summary>
        private static bool MouseDownPrefix(int __0, ref bool __result)
        {
            try
            {
                if (RaidBrush.Active && __0 == 0)
                {
                    __result = false;
                    return false;
                }
            }
            catch { }
            return true;
        }

        // ═══════════ ① 临时敌对 ═══════════

        private static bool IsEnemyPrefix(Kingdom __instance, Kingdom __0, ref bool __result)
        {
            try
            {
                // 2026-12-15 修：停战/关系重算时，原版会拿「已亡/失效王国」来调 isEnemy
                //   （DiplomacyRelation.recalculate ← KingdomOpinion.calculate ← OpinionLibrary）——
                //   原版 Kingdom.isEnemy 内部（isCiv / isFoe / isInWarWith 链）对死国会 NRE（报错刷屏）。
                //   这里先把死国兜掉：死国非敌，直接返回 false 且不调用原版；保留 isEnemy(null)=true 语义。
                if (__0 == null) { __result = true; return false; }
                if (__instance == null || !__instance.exists) { __result = false; return false; }
                if (!__0.exists || !__0.isAlive()) { __result = false; return false; }

                if (RaidSystem.Enabled && RaidSystem.IsRaidEnemyPair(__instance, __0))
                {
                    __result = true;
                    return false;
                }

                // 2026-12-20 流寇：被掠过的国 ↔ 流寇 = 仇怨敌对（弃寨清仇后失效）；劫掠窗口内也算敌对
                if (BanditSystem.Enabled && BanditSystem.IsBanditEnemyPair(__instance, __0))
                {
                    __result = true;
                    return false;
                }
            }
            catch { }
            return true;
        }

        // ═══════════ ② 劫掠队可打平民 ═══════════

        private static void CanAttackPostfix(BaseSimObject __instance, BaseSimObject __0, bool __1, bool __2, ref bool __result)
        {
            try
            {
                if (!__1) return;

                int rule = RaidSystem.Enabled ? RaidSystem.RaidAttackRule(__instance, __0) : 0;
                if (rule == 0 && BanditSystem.Enabled) rule = BanditSystem.BanditAttackRule(__instance, __0);

                if (rule < 0)
                {
                    // 劫掠期间：非参战方（别城军队/城楼等）一律不能打
                    __result = false;
                    return;
                }

                if (rule > 0)
                {
                    if (__result) return;

                    // 放宽平民限制前，保留原版该有的基本护栏
                    if (__0 == null || !__0.isAlive()) return;
                    if (__0.isActor())
                    {
                        Actor ta = __0.a;
                        if (ta == null || ta.asset == null || !ta.asset.can_be_killed_by_stuff) return;
                        if (ta.isInsideSomething()) return;
                    }
                    __result = true;
                }
            }
            catch { }
        }

        // ═══════════ ③ 战损统计 ═══════════

        private static void DiePrefix(Actor __instance, AttackType __1)
        {
            try
            {
                if (__instance == null) return;
                if (RaidSystem.Enabled) RaidSystem.NoteDeath(__instance, __1);
                if (BanditSystem.Enabled) BanditSystem.NoteDeath(__instance, __1);
            }
            catch { }
        }

        // ═══════════ ④ 房屋损毁统计 ═══════════

        private static void DestroyBuildingPrefix(Building __instance)
        {
            try
            {
                if (__instance == null) return;
                if (RaidSystem.Enabled) RaidSystem.NoteHouseDestroyed(__instance);
                if (BanditSystem.Enabled) BanditSystem.NoteHouseDestroyed(__instance);
            }
            catch { }
        }

        // ═══════════ ⑤ 劫掠之伤忠诚项 ═══════════

        private static void AfterLoyaltyInit(LoyaltyLibrary __instance)
        {
            try
            {
                LoyaltyLibrary lib = __instance ?? AssetManager.loyalty_library;
                if (lib == null || lib.list == null) return;

                foreach (LoyaltyAsset a in lib.list)
                    if (a != null && a.id == LoyaltyAssetId) return;

                var asset = new LoyaltyAsset
                {
                    id = LoyaltyAssetId,
                    translation_key = LoyaltyLocaleKey,
                    calc = new LoyaltyDelegateCalc(RaidLoyaltyCalc)
                };
                lib.list.Add(asset);
                ExtLog.Info("RaidPatch: 已注册忠诚项「劫掠之伤」（被掠城 −10）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("RaidPatch: 注册忠诚项失败 " + e.Message);
            }
        }

        private static int RaidLoyaltyCalc(City pCity)
        {
            try
            {
                if (pCity == null || pCity.data == null) return 0;

                int year = -1;
                pCity.data.get(RaidSystem.KeySackedYear, out year, -1);
                if (year < 0) return 0;

                int now = Date.getCurrentYear();
                if (now - year <= LOYALTY_YEARS - 1) return LOYALTY_PENALTY;
            }
            catch { }
            return 0;
        }
    }
}
