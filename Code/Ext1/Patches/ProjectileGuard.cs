using System;
using System.Reflection;
using HarmonyLib;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Patches
{
    /// <summary>
    /// 射物守卫（2026-12-16 晚）：修「原版 Projectile.start 收到 null/无效 projectile id → ArgumentNullException
    /// → 留下 asset 为空的射物 → 之后每帧 Projectile.updateVelocity / checkHitOnNearbyUnits NRE 洪流」。
    ///
    /// 现象（年 82 局，L5620 起）：`Raid: [信宜] 劫掠 [邯郸] 成功` → 邯郸 被打空 → 城变 neutral（易主）→
    ///   紧接着 `ArgumentNullException: key` at AssetLibrary.get ← Projectile.start (pAssetID=null) ←
    ///   ProjectileManager.spawn ← CombatActionLibrary.attackRangeAction ← Actor.tryToAttack；随后 85 条
    ///   `NullReferenceException at Projectile.checkHitOnNearbyUnits / updateVelocity`。
    ///
    /// 根因：原版 `tryToAttack` 里 `projectile_id = actor.getWeaponAsset().projectile`、`is_projectile = hasRangeAttack()`；
    ///   单位的 `_attack_asset` 缓存（远程）与实际武器/默认攻击（无 projectile）不一致时（城易主/装备被清等），
    ///   就会以 null 射物 id 调 attackRangeAction。属原版边缘 bug。
    ///
    /// 修法：`Projectile.start` 前缀——若射物 id 为空/无效 → 替换为有效射物 `"arrow"`，并记录射手信息
    ///   （前几次）便于确认元凶；不改变战斗逻辑，只避免抛错和空射物。
    /// </summary>
    internal static class ProjectileGuard
    {
        public static bool Enabled = true;
        public static int Guarded;
        private static bool _installed;
        private const string FallbackId = "arrow";

        public static void Reset()
        {
            Guarded = 0;
        }

        public static void Install(Harmony pHarmony)
        {
            if (_installed) return;
            _installed = true;
            try
            {
                MethodInfo m = typeof(Projectile).GetMethod("start",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m == null)
                {
                    ExtLog.Warn("ProjectileGuard: 未找到 Projectile.start");
                    return;
                }
                pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(ProjectileGuard), nameof(StartPrefix)));
                ExtLog.Info("ProjectileGuard: 已挂 Projectile.start（射物 id 为空/无效 → 兜底 arrow）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("ProjectileGuard.Install: " + e.Message);
            }
        }

        /// <summary>Projectile.start(BaseSimObject pInitiator, BaseSimObject pTarget, Vector3, Vector3, string pAssetID, ...) —— __4 = pAssetID。</summary>
        private static bool StartPrefix(BaseSimObject __0, ref string __4)
        {
            if (!Enabled) return true;
            try
            {
                bool bad = string.IsNullOrEmpty(__4);
                if (!bad)
                {
                    try
                    {
                        if (AssetManager.projectiles == null || AssetManager.projectiles.get(__4) == null) bad = true;
                    }
                    catch { bad = true; }
                }
                if (!bad) return true;

                string old = __4 ?? "null";
                __4 = FallbackId;
                Guarded++;
                if (Guarded <= 8 || (Guarded % 20) == 0)
                {
                    string shooter = "?";
                    try
                    {
                        Actor a = __0 as Actor;
                        if (a != null)
                        {
                            shooter = (a.asset != null ? a.asset.id : "?")
                                + " 国[" + (a.kingdom != null ? a.kingdom.name : "-") + "]"
                                + " 城[" + (a.city != null ? a.city.name : "-") + "]";
                        }
                    }
                    catch { }
                    ExtLog.Info($"ProjectileGuard: 射物 id 无效（{old}）→ 兜底 {FallbackId}；射手 {shooter}（累计 {Guarded} 次）");
                }
            }
            catch { }
            return true;
        }
    }
}
