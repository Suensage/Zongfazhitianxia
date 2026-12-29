using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Cities
{
    /// <summary>
    /// 需求2：按城市档位决定反叛阈值与概率。
    ///
    /// ═══ 用户确认的规则 ═══
    ///
    ///   忠诚度阈值：
    ///     直属 -999（永不叛乱）
    ///     藩属 -40
    ///     羁縻 0
    ///
    ///   概率模型：模仿「死亡率 vs 年龄」
    ///     · 未低于阈值 → 0%
    ///     · 低于阈值越多 → 概率越大
    ///     · 低到底线 → 100%
    ///
    /// ═══ 引用的死亡率模型 ═══
    ///
    /// 本体 LifespanRuleCore.DeathChance(age, lifespan)：
    ///
    ///     if (age &lt;= lifespan) return 0;               // 未到期必不死
    ///     hard = lifespan × (1 + GRACE);               // 硬上限 GRACE = 0.06（2026-12-24起）
    ///     if (age &gt;= hard) return 1;                   // 到上限必死
    ///     t = (age - lifespan) / (hard - lifespan);    // 0~1
    ///     return pow(t, CURVE_POWER);                  // 幂曲线 POWER = 3
    ///
    /// 曲线形状：**平缓起步 → 加速 → 陡增 → 必死**
    ///
    /// ═══ 同构映射 ═══
    ///
    ///     lifespan  ←→ threshold   （阈值 = 起点）
    ///     hard      ←→ floor       （低到此处必反）
    ///     age       ←→ loyalty     （当前忠诚度）
    ///
    ///     if (loyalty &gt;= threshold) return 0;
    ///     if (loyalty &lt;= floor)     return 1;
    ///     t = (threshold - loyalty) / SPAN;
    ///     return pow(t, 3);
    ///
    ///   floor = threshold - SPAN，SPAN = 60
    ///     藩属：-40 → -100
    ///     羁縻：  0 →  -60
    /// ═══
    /// </summary>
    internal static class CityRebellionSystem
    {
        private static bool _patched;

        // ═══════════ 参数 ═══════════

        public const int THRESHOLD_DIRECT = -9999;
        public const int THRESHOLD_VASSAL = -40;
        public const int THRESHOLD_JIMI = 0;

        /// <summary>从阈值到「必然叛乱」的跨度。</summary>
        public const int SPAN = 60;

        /// <summary>city.data：叛城原属国 id（2026-12-16 晚：原国收回 → 本纪「之乱平」）。</summary>
        public const string KeyRebelledFrom = "ext1_rebelled_from";

        /// <summary>曲线幂次（与本体 OLD_AGE_CURVE_POWER 一致）。</summary>
        public const float CURVE_POWER = 3f;

        public static int ThresholdOf(CityTier pTier)
        {
            switch (pTier)
            {
                case CityTier.Direct: return THRESHOLD_DIRECT;
                case CityTier.Jimi: return THRESHOLD_JIMI;
                default: return THRESHOLD_VASSAL;
            }
        }

        // ═══════════ 概率模型 ═══════════

        /// <summary>计算反叛概率（0~1）。</summary>
        public static float RebellionChance(int pLoyalty, CityTier pTier)
        {
            if (pTier == CityTier.Direct) return 0f;

            int threshold = ThresholdOf(pTier);
            int floor = threshold - SPAN;

            if (pLoyalty >= threshold) return 0f;
            if (pLoyalty <= floor) return 1f;

            float t = (float)(threshold - pLoyalty) / SPAN;
            t = Mathf.Clamp01(t);

            return Mathf.Pow(t, CURVE_POWER);
        }

        // ═══════════ 诊断 ═══════════

        public static int Checked;
        public static int Fired;

        /// <summary>总开关。</summary>
        public static bool Enabled = true;

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // 2026-12-16 晚：叛城被原国收回 → 本纪「X之乱平」（City.joinAnotherKingdom postfix）
            try
            {
                MethodInfo mj = typeof(City).GetMethod("joinAnotherKingdom",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new Type[] { typeof(Kingdom), typeof(bool), typeof(bool) }, null);
                if (mj != null)
                {
                    pHarmony.Patch(mj, postfix: new HarmonyMethod(typeof(CityRebellionSystem), nameof(AfterJoinKingdom)));
                    ExtLog.Info("CityRebellion: 已挂 City.joinAnotherKingdom（叛城被原国收回 → 本纪「之乱平」）");
                }
                else ExtLog.Warn("CityRebellion: 未找到 City.joinAnotherKingdom");
            }
            catch (Exception e) { ExtLog.Warn("CityRebellion: joinAnotherKingdom 挂载失败 " + e.Message); }

            Type t = ZfzBridge.FindType("Chinese_Name.lineage.RebellionPlanner");
            if (t == null)
            {
                ExtLog.Warn("CityRebellion: 未找到 RebellionPlanner");
                return;
            }

            MethodInfo m = ZfzBridge.FindMethod(t, "Build", 1);
            if (m == null)
            {
                ExtLog.Warn("CityRebellion: 未找到 RebellionPlanner.Build");
                return;
            }

            try
            {
                // Prefix + Postfix：
                //   Prefix  把「按我们的阈值该参与」的城忠诚度临时改成 -999，
                //           骗过原版的 -50 硬门槛，让它进入候选池。
                //   Postfix 按概率决定是否真的叛乱，然后还原忠诚度。
                pHarmony.Patch(m,
                    prefix:  new HarmonyMethod(typeof(CityRebellionSystem), nameof(BuildPrefix)),
                    postfix: new HarmonyMethod(typeof(CityRebellionSystem), nameof(BuildPostfix)));
                _patched = true;
                ExtLog.Info("CityRebellion: 已挂载 RebellionPlanner.Build（Prefix 放宽门槛 + Postfix 概率判定）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("CityRebellion: 挂载失败 " + e.Message);
            }
        }

        // ═══════════ Prefix：放宽原版门槛 ═══════════

        /// <summary>本轮被临时改过忠诚度的城：cityId → 原值。</summary>
        private static readonly Dictionary<long, int> _fakedLoyalty = new Dictionary<long, int>();

        /// <summary>
        /// RebellionPlanner.Build 的 Prefix。
        ///
        /// ═══ 为什么要伪造 ═══
        ///
        /// 原版 Build 里有一行硬门槛：
        ///     if (city.Loyalty >= REBELLION_LOYALTY_FLOOR) continue;   // -50
        ///
        /// 但我们的阈值更宽松（藩属 -40 / 羁縻 0）。
        /// 忠诚度 -30 的羁縻城按我们算概率 100%，却因为 -30 >= -50 被原版直接过滤，
        /// Postfix 拿到空 seeds 什么也做不了 → 「100% 概率却不叛乱」。
        ///
        /// 所以先把它临时改成 -999（必过门槛），Postfix 里再还原。
        /// ═══
        /// </summary>
        private static void BuildPrefix(object[] __args)
        {
            _fakedLoyalty.Clear();

            try
            {
                var cities = __args != null && __args.Length > 0
                    ? __args[0] as IList : null;
                if (cities == null) return;

                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                int faked = 0;

                for (int i = 0; i < cities.Count; i++)
                {
                    object rc = cities[i];
                    if (rc == null) continue;

                    Type t = rc.GetType();
                    FieldInfo fiId = t.GetField("Id", F);
                    FieldInfo fiLoyalty = t.GetField("Loyalty", F);
                    FieldInfo fiCapital = t.GetField("Capital", F);
                    if (fiId == null || fiLoyalty == null) continue;

                    long id = Convert.ToInt64(fiId.GetValue(rc));
                    int loyalty = Convert.ToInt32(fiLoyalty.GetValue(rc));

                    // 首都永不叛乱
                    bool capital = fiCapital != null && Convert.ToBoolean(fiCapital.GetValue(rc));
                    if (capital) continue;

                    City city = FindCity(id);
                    if (city == null) continue;

                    CityTier tier = CityNaturalization.GetTier(city);
                    if (tier == CityTier.Direct) continue;

                    // 我们的阈值：低于它才应该参与
                    int threshold = ThresholdOf(tier);
                    if (loyalty >= threshold) continue;

                    // 骗过原版门槛
                    _fakedLoyalty[id] = loyalty;
                    fiLoyalty.SetValue(rc, -999);
                    faked++;
                }

                if (faked > 0 && ExtLog.Verbose)
                    ExtLog.Debug($"CityRebellion: 临时放宽 {faked} 座城的门槛");
            }
            catch (Exception e)
            {
                ExtLog.Debug("CityRebellion.BuildPrefix: " + e.Message);
            }
        }

        // ═══════════ Postfix：过滤计划 ═══════════

        /// <summary>
        /// RebellionPlanner.Build 的 Postfix。
        ///
        /// 原方法已经按「loyalty &lt; -50」筛出了参与城并算好地盘分配。
        /// 我们在此基础上：
        ///   ① 按各城的档位阈值重新判定（直属去掉，藩属 -40，羁縻 0）
        ///   ② 通过概率曲线决定是否真的发起
        ///   ③ 被否决的城从 Seeds 里移除，并从 Owners 里清掉
        ///
        /// 若所有种子都被否决，返回空计划（本次不叛乱）。
        /// </summary>
        private static void BuildPostfix(object __result)
        {
            if (__result == null) return;

            try
            {
                Type tPlan = __result.GetType();
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                FieldInfo fiSeeds = tPlan.GetField("Seeds", F);
                FieldInfo fiOwners = tPlan.GetField("Owners", F);
                if (fiSeeds == null) return;

                var seeds = fiSeeds.GetValue(__result) as IList;
                if (seeds == null || seeds.Count == 0) return;

                var owners = fiOwners != null ? fiOwners.GetValue(__result) as IDictionary : null;

                // ── 逐个审查种子 ──
                var rejected = new List<long>();

                for (int i = seeds.Count - 1; i >= 0; i--)
                {
                    object seedObj = seeds[i];
                    if (seedObj == null) { seeds.RemoveAt(i); continue; }

                    long cityId = Convert.ToInt64(seedObj);
                    Checked++;

                    if (!Approve(cityId))
                    {
                        rejected.Add(cityId);
                        seeds.RemoveAt(i);
                    }
                }

                // ── 从 Owners 里清掉被否决的种子所辖城市 ──
                if (owners != null && rejected.Count > 0)
                {
                    var toRemove = new List<object>();

                    foreach (DictionaryEntry kv in owners)
                    {
                        object owner = kv.Value;
                        if (owner == null) continue;

                        long ownerId = Convert.ToInt64(owner);
                        if (rejected.Contains(ownerId)) toRemove.Add(kv.Key);
                    }

                    foreach (object k in toRemove) owners.Remove(k);
                }

                if (rejected.Count > 0)
                {
                    ExtLog.Info($"CityRebellion: 否决 {rejected.Count} 个种子，剩余 {seeds.Count} 个");
                }

                // 2026-12-15：叛乱计划里 据点 不随种子划给新国（据点应留在原国，随原国生死）
                if (owners != null)
                {
                    var strongKeys = new List<object>();
                    foreach (DictionaryEntry kvs in owners)
                    {
                        long cid = -1L;
                        try { cid = Convert.ToInt64(kvs.Key); } catch { continue; }
                        City oc = FindCity(cid);
                        if (oc != null && ZongFaZhiExt.States.StateKindSystem.GetCityKind(oc) == ZongFaZhiExt.States.StateKind.Stronghold)
                            strongKeys.Add(kvs.Key);
                    }
                    for (int si = 0; si < strongKeys.Count; si++) owners.Remove(strongKeys[si]);
                }

                // 2026-12-16 晚：给将叛的种子城标「原属国 id」→ 原国收回时记「之乱平」
                for (int i = 0; i < seeds.Count; i++)
                {
                    long cid = -1L;
                    try { cid = Convert.ToInt64(seeds[i]); } catch { continue; }
                    City sc = FindCity(cid);
                    if (sc == null || sc.data == null || sc.kingdom == null) continue;
                    try { sc.data.set(KeyRebelledFrom, sc.kingdom.getID()); } catch { }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("CityRebellion.BuildPostfix: " + e.Message);
            }
        }

        /// <summary>城易主后：若叛城被原属国收回 → 本纪「X之乱平」；被别国所占则清标记（不记）。</summary>
        private static void AfterJoinKingdom(City __instance, Kingdom __0)
        {
            try
            {
                if (__instance == null || __instance.data == null || __0 == null) return;
                long from = -1L;
                try { __instance.data.get(KeyRebelledFrom, out from, -1L); } catch { }
                if (from < 0L) return;
                try { __instance.data.set(KeyRebelledFrom, -1L); } catch { }
                if (__0.getID() != from) return;
                try { ZongFaZhiExt.Chronicle.Ext1Chronicle.RebellionQuelled(__0, __instance); } catch { }
            }
            catch { }
        }

        /// <summary>审查一个种子城市是否该参与叛乱。</summary>
        private static bool Approve(long pCityId)
        {
            try
            {
                City city = FindCity(pCityId);
                if (city == null) return false;

                // 2026-12-15：据点 不参与叛乱（据点若成新国唯一城 → 无地之国注销 → 据点悬空 → 原版 NRE 洪流）
                if (ZongFaZhiExt.States.StateKindSystem.GetCityKind(city) == ZongFaZhiExt.States.StateKind.Stronghold) return false;

                // 首都永不反叛
                try { if (city.isCapitalCity()) return false; } catch { }

                CityTier tier = CityNaturalization.GetTier(city);

                // 直属：永不
                if (tier == CityTier.Direct) return false;

                // 用 Prefix 里还原的原忠诚度（快照里是伪造的 -999）
                int loyalty;
                if (!_fakedLoyalty.TryGetValue(pCityId, out loyalty))
                    loyalty = SafeLoyalty(city);

                float p = RebellionChance(loyalty, tier);

                if (p <= 0f) return false;

                // 必然叛乱
                if (p >= 1f)
                {
                    Fired++;
                    ExtLog.Info($"CityRebellion: {city.name}（{CityNaturalization.TierName(tier)}）" +
                                $"忠诚度 {loyalty} ≥ 必反线 → 参与叛乱");
                    return true;
                }

                bool fired = UnityEngine.Random.value <= p;

                if (fired)
                {
                    Fired++;
                    ExtLog.Info($"CityRebellion: {city.name}（{CityNaturalization.TierName(tier)}）" +
                                $"忠诚度 {loyalty} → 反叛概率 {p:P0} → 触发！");
                }
                else if (Fired < 3 || Checked % 20 == 0)
                {
                    ExtLog.Info($"CityRebellion: {city.name}（{CityNaturalization.TierName(tier)}）" +
                                $"忠诚度 {loyalty} → 反叛概率 {p:P0} → 未触发");
                }

                return fired;
            }
            catch (Exception e)
            {
                ExtLog.Debug("CityRebellion.Approve: " + e.Message);
                return false;
            }
        }

        private static int SafeLoyalty(City pCity)
        {
            try { return pCity.getLoyalty(true); }
            catch { return 0; }
        }

        private static City FindCity(long pCityId)
        {
            try
            {
                if (World.world == null || World.world.cities == null) return null;
                return World.world.cities.get(pCityId);
            }
            catch { return null; }
        }

        // ═══════════ 查询（供 UI） ═══════════

        /// <summary>取某城的反叛概率（显示用）。</summary>
        public static float GetChance(City pCity)
        {
            if (pCity == null) return 0f;
            CityTier tier = CityNaturalization.GetTier(pCity);
            return RebellionChance(SafeLoyalty(pCity), tier);
        }

        // ═══════════ 三个判定时机 ═══════════

        /// <summary>
        /// 时机 ①：每年一次。
        ///
        /// 由 GeoRegionMapPainter.Tick 的年度检查调用。
        /// </summary>
        public static void AnnualCheck()
        {
            if (!Enabled) return;
            RunCheck("年度");
        }

        /// <summary>
        /// 时机 ②：新王即位。
        /// 由纪元/即位流程调用。
        /// </summary>
        public static void OnAccession(Kingdom pKingdom)
        {
            if (!Enabled || pKingdom == null) return;
            RunCheck("新王即位：" + (pKingdom.name ?? "?"));
        }

        /// <summary>
        /// 时机 ③：更换太守。
        /// </summary>
        public static void OnLeaderChanged(City pCity)
        {
            if (!Enabled || pCity == null) return;
            RunCheck("换太守：" + (pCity.name ?? "?"));
        }

        /// <summary>
        /// 执行一次完整的叛乱判定。
        ///
        /// 直接构造候选列表调原版 Build（Prefix 负责放宽门槛、Postfix 负责概率），
        /// 若最后有种子则触发叛乱。
        /// </summary>
        private static void RunCheck(string pReason)
        {
            try
            {
                if (World.world == null || World.world.kingdoms == null) return;

                int year = Date.getCurrentYear();
                _checkCount++;

                if (ExtLog.Verbose)
                    ExtLog.Debug($"CityRebellion: [{pReason}] 第 {_checkCount} 次判定，年 {year}");

                // 逐个王国检查
                List<Kingdom> kingdoms = World.world.kingdoms.list;
                if (kingdoms == null) return;

                for (int i = 0; i < kingdoms.Count; i++)
                {
                    Kingdom k = kingdoms[i];
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt()) continue; } catch { }

                    TryRebel(k, pReason);
                }
            }
            catch (Exception e)
            {
                ExtLog.Warn("CityRebellion.RunCheck: " + e.Message);
            }
        }

        private static int _checkCount;

        /// <summary>对单个王国尝试触发叛乱。</summary>
        private static void TryRebel(Kingdom pKingdom, string pReason)
        {
            try
            {
                // 构造城市快照（复用本体的 CaptureCities）
                Type tEffects = ZfzBridge.FindType("Chinese_Name.lineage.SuccessionEffects");
                if (tEffects == null) return;

                MethodInfo miCapture = tEffects.GetMethod("CaptureCities",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                if (miCapture == null) return;

                object snapshots = miCapture.Invoke(null, new object[] { pKingdom });
                var cities = snapshots as IList;
                if (cities == null || cities.Count == 0) return;

                // 调原版 Build（Prefix/Postfix 会介入）
                Type tPlanner = ZfzBridge.FindType("Chinese_Name.lineage.RebellionPlanner");
                if (tPlanner == null) return;

                MethodInfo miBuild = ZfzBridge.FindMethod(tPlanner, "Build", 1);
                if (miBuild == null) return;

                object plan = miBuild.Invoke(null, new object[] { snapshots });
                if (plan == null) return;

                // 检查是否有种子
                FieldInfo fiSeeds = plan.GetType().GetField("Seeds",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var seeds = fiSeeds?.GetValue(plan) as IList;

                if (seeds == null || seeds.Count == 0) return;

                ExtLog.Info($"CityRebellion: [{pReason}] {pKingdom.name} 有 {seeds.Count} 城叛乱");

                // 2026-12-29 财政入史：捕获实际生效的欠账忠诚扣与真实叛城名。只作因果注记，
                // 不改动原有随机判定、城市选择或执行；没有欠账时 historyPenalty=0，完全不介入。
                List<string> historyCityNames = new List<string>();
                long historyDebt = 0;
                int historyPenalty = 0;
                try
                {
                    historyDebt = ZongFaZhiExt.Economy.FiscalArrearsLedger.GetDebt(pKingdom);
                    historyPenalty = ZongFaZhiExt.Economy.FiscalArrearsLedger.CityLoyaltyPenalty(pKingdom);
                    if (historyPenalty > 0)
                    {
                        for (int si = 0; si < seeds.Count; si++)
                        {
                            long cid = -1L;
                            try { cid = Convert.ToInt64(seeds[si]); } catch { continue; }
                            City hc = FindCity(cid);
                            if (hc != null && !string.IsNullOrEmpty(hc.name)) historyCityNames.Add(hc.name);
                        }
                    }
                }
                catch { historyPenalty = 0; historyCityNames.Clear(); }

                // 调本体的 ExecuteRebellion 执行
                MethodInfo miExec = tEffects.GetMethod("ExecuteRebellion",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                if (miExec != null)
                {
                    Type tSnapList = typeof(List<>).MakeGenericType(
                        ZfzBridge.FindType("Chinese_Name.lineage.RebellionCity") ?? typeof(object));

                    miExec.Invoke(null, new object[] {
                        pKingdom, snapshots, plan,
                        Enum.Parse(miExec.GetParameters()[3].ParameterType, "ForeignReform"),
                        -1L
                    });
                }
                try
                {
                    if (historyPenalty > 0 && historyCityNames.Count > 0)
                    {
                        ZongFaZhiExt.Chronicle.FiscalChronicle.DebtDrivenRebellion(
                            pKingdom, Date.getCurrentYear(), historyCityNames, historyDebt, historyPenalty);
                    }
                }
                catch (Exception he) { ExtLog.Debug("CityRebellion.History: " + he.Message); }
            }
            catch (Exception e)
            {
                ExtLog.Debug("CityRebellion.TryRebel: " + e.Message);
            }
        }

        /// <summary>
        /// 强制让某个城市叛乱（供都尉叛乱等外部触发）。
        ///
        /// 直接对该城单独跑一次 Build + ExecuteRebellion，
        /// 不经过概率判定（调用方已经判定过了）。
        /// </summary>
        public static void ForceRebel(City pCity)
        {
            try
            {
                if (pCity == null || pCity.data == null) return;

                // 2026-12-15：据点 不 强制叛乱（否则新国只剩据点 → 无地注销 → NRE）
                if (ZongFaZhiExt.States.StateKindSystem.GetCityKind(pCity) == ZongFaZhiExt.States.StateKind.Stronghold) return;

                Kingdom kingdom = pCity.kingdom;
                if (kingdom == null || kingdom.data == null) return;

                Type tEffects = ZfzBridge.FindType("Chinese_Name.lineage.SuccessionEffects");
                Type tPlanner = ZfzBridge.FindType("Chinese_Name.lineage.RebellionPlanner");
                if (tEffects == null || tPlanner == null) return;

                MethodInfo miCapture = tEffects.GetMethod("CaptureCities",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo miBuild = ZfzBridge.FindMethod(tPlanner, "Build", 1);
                MethodInfo miExec = tEffects.GetMethod("ExecuteRebellion",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                if (miCapture == null || miBuild == null || miExec == null) return;

                object snapshots = miCapture.Invoke(null, new object[] { kingdom });
                if (snapshots == null) return;

                // 把该城的 Loyalty 临时压到必反，确保它成为种子
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var list = snapshots as IList;
                if (list != null)
                {
                    long cid = pCity.getID();
                    for (int i = 0; i < list.Count; i++)
                    {
                        object rc = list[i];
                        if (rc == null) continue;
                        FieldInfo fiId = rc.GetType().GetField("Id", F);
                        if (fiId == null) continue;
                        if (Convert.ToInt64(fiId.GetValue(rc)) != cid) continue;

                        FieldInfo fiL = rc.GetType().GetField("Loyalty", F);
                        if (fiL != null)
                        {
                            int orig = Convert.ToInt32(fiL.GetValue(rc));
                            _fakedLoyalty[cid] = orig;
                            fiL.SetValue(rc, -999);
                        }
                        break;
                    }
                }

                object plan = miBuild.Invoke(null, new object[] { snapshots });
                if (plan == null) return;

                FieldInfo fiSeeds = plan.GetType().GetField("Seeds", F);
                var seeds = fiSeeds?.GetValue(plan) as IList;
                if (seeds == null || seeds.Count == 0) return;

                miExec.Invoke(null, new object[] {
                    kingdom, snapshots, plan,
                    Enum.Parse(miExec.GetParameters()[3].ParameterType, "ForeignReform"),
                    -1L
                });

                Fired++;
                ExtLog.Info($"CityRebellion: 强制触发 {pCity.name} 叛乱");

                // 记入国史 + 飞字
                try
                {
                    ZongFaZhiExt.Chronicle.Ext1Chronicle.RebellionOutbreak(kingdom, pCity);
                }
                catch (Exception ce) { ExtLog.Debug("叛乱事件记录失败 " + ce.Message); }
            }
            catch (Exception e)
            {
                ExtLog.Warn("CityRebellion.ForceRebel: " + e.Message);
            }
        }

        public static void Reset()
        {
            Checked = Fired = 0;
            _fakedLoyalty.Clear();
            _checkCount = 0;
        }
    }
}
