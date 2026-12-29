using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.States;
using ZongFaZhiExt.Cities;
using ZongFaZhiExt.Chronicle;

namespace ZongFaZhiExt.Armies
{
    /// <summary>
    /// 中央军（2026-12-22，用户拍板）—— 直属于王国（国君）的常备军，不属任何城市；每国至多 1 支；仅农耕国。
    ///
    /// 复用「旁路军」旁路（AuxArmySystem）：ext1_aux_army=true + ext1_aux_kind="中央军"，
    ///   _city = 都城（getCity()=首都，**不写 capital.army**），_kingdom = 国。
    ///   → 读档（loadData 旁路）、BehCheckCityActorArmyGroup 跳过、军志/從征（IsRegularArmy 放行 IsAux）全部白拿；
    ///     招安军年检按 kind=="招安" 分流，不碰中央军；旁路维护（MaintainAuxArmies）对 kind=="中央军" 跳过，
    ///     由本类的 MaintainCentral 管（空/国亡/都城失 → 撤销；校尉缺位 → 从成员选最高 warfare 继任）。
    ///
    /// 规则（用户拍板）：
    ///   · 资格：农耕国 + 城≥3 + 人口≥120 + 有都城 + 立国(国史 firstSeen)≥3 年；不满足且已有 → 撤销。
    ///   · 地方军削减：有中央军的农耕国 → 各城 warrior_slots ×0.75（City.updateCityStatus postfix，下限 2）。
    ///   · 定额：S = Σ city.getMaxWarriors()；Q = clamp(ceil(S×0.20), 6, 30)，且 ≤ ceil(人口×8%)。
    ///   · 成立：选武将（warfare 最高，排除国君/太守/在任都尉）为中军校尉；从各城主军抽 25%（≥1 人/城，不动队长）
    ///     → 改籍都城入中央军；不足 Q → 首都无军战士 → 首都成年居民征新兵；仍不足以实有为准。
    ///   · 每年（跨年）年检：count≤3 → 撤销；count<Q → 补满 Q（首都无军战士 → 首都居民 → 各城主军超额部分）；
    ///     校尉缺位 → 成员里选；国非农耕/城少/人口少/无都城 → 撤销。
    ///   · 常饷：每年 人数 ×0.20 gold（国库 → 城金；粮抵 ≤90%；欠 → 每缺 5 gold 逃兵 1 人）。
    /// </summary>
    internal static class CentralArmySystem
    {
        internal const string KindValue = "中央军";
        internal const string KeyCentralId = "ext1_central_army_id";
        internal const string KeyCentralSince = "ext1_central_since";
        internal const string KeyCentralOfficerId = "ext1_central_officer_id";
        internal const string KeyCentralOfficerName = "ext1_central_officer_name";

        private const int MinCities = 3;
        private const int MinPopulation = 120;
        private const int MinFoundedYears = 3;
        private const double LocalCutRatio = 0.75;
        private const double QuotaRatio = 0.20;
        private const int QuotaMin = 6;
        private const int QuotaMax = 30;
        private const double QuotaPopRatio = 0.08;
        private const double UpkeepPerHead = 0.20;
        private const int UpkeepDesertPerGold = 5;
        private const int UpkeepKeepPerCity = 5;

        private static readonly string[] ArmySuffixes = { "羽林军", "中军", "宿卫军", "禁军", "虎贲军" };

        private static bool _patched;
        private static object _worldRef;
        private static int _lastYear = int.MinValue;
        private static int _frame;

        internal static bool IsCentral(Army pArmy)
        {
            try { return pArmy != null && pArmy.data != null && AuxArmySystem.IsAux(pArmy) && AuxArmySystem.KindOf(pArmy) == KindValue; }
            catch { return false; }
        }

        /// <summary>该王国当前是否有中央军（按 kind 扫世界军队；军队数很少，够快）。</summary>
        internal static bool HasCentral(Kingdom k)
        {
            return FindCentral(k) != null;
        }

        /// <summary>中央军归属的王国：以「都城所在国」为准（校尉若被掠走/改籍，army.getKingdom() 会跟着校尉的国籍跑偏）。</summary>
        internal static Kingdom OwnerKingdom(Army a)
        {
            try
            {
                if (a == null || a.data == null) return null;
                City c = null; try { c = a.getCity(); } catch { }
                if (c != null && c.data != null && c.kingdom != null && c.kingdom.data != null) return c.kingdom;
                return a.getKingdom();
            }
            catch { return null; }
        }

        internal static List<Army> FindAllCentral(Kingdom k)
        {
            var res = new List<Army>();
            try
            {
                if (k == null || k.data == null || World.world == null || World.world.armies == null) return res;
                long want = k.getID();
                List<Army> list = World.world.armies.list;
                if (list == null) return res;
                for (int i = 0; i < list.Count; i++)
                {
                    Army a = list[i];
                    if (a == null || a.data == null || a.isRekt() || !a.isAlive()) continue;
                    if (!IsCentral(a)) continue;
                    Kingdom ak = OwnerKingdom(a);
                    if (ak != null && ak.getID() == want) res.Add(a);
                }
            }
            catch { }
            return res;
        }

        internal static Army FindCentral(Kingdom k)
        {
            var all = FindAllCentral(k);
            return all.Count > 0 ? all[0] : null;
        }

        // ══════════════════════ 安装 / Tick ══════════════════════

        internal static void Install(Harmony pHarmony)
        {
            if (_patched) return;
            _patched = true;
            try
            {
                MethodInfo m = typeof(City).GetMethod("updateCityStatus",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(CentralArmySystem), nameof(CityStatusPostfix)));
                    ExtLog.Info("CentralArmy: 已挂 City.updateCityStatus（有中央军的农耕国 → 地方 warrior_slots ×0.75）");
                }
                else ExtLog.Warn("CentralArmy: 未找到 City.updateCityStatus");

                // 2026-12-22：兜底 —— 无主酱/缺 original_actor_asset 的王国在画军队旗帜时 Kingdom.getFounderSpecies 会
                //   AssetLibrary.get(null) → ArgumentNullException（NameplateText.showTextArmy → ArmyBanner.setupBanner）。
                //   本来只是「有军队的王国才会画旗」，中央军让这种王国第一次有了军队 → 暴露。这里给 null 兜底，绝不再抛。
                MethodInfo sp = typeof(Kingdom).GetMethod("getFounderSpecies",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (sp != null)
                {
                    pHarmony.Patch(sp, prefix: new HarmonyMethod(typeof(CentralArmySystem), nameof(FounderSpeciesPrefix)));
                    ExtLog.Info("CentralArmy: 已挂 Kingdom.getFounderSpecies（original_actor_asset 为空时兜底，防 ArmyBanner NRE）");
                }

                // 2026-12-22 兜底：王国移除前把仍挂在它名下的残余单位改籍野人国。
                //   原版 makeSurvivorsToNomads 只看 pKingdom.units（可能是陈旧缓存、且跳船/跳未注销单位），漏网者带着已销毁的 kingdom
                //   → 之后 ChunkObjectContainer.addActor / UnitLayer.UpdateDirty / DecisionChecks 一连串 NRE（230 年 宋朝注销 / 招安国除后 179 条）。
                MethodInfo rem = typeof(KingdomManager).GetMethod("removeObject",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (rem != null)
                {
                    pHarmony.Patch(rem, prefix: new HarmonyMethod(typeof(CentralArmySystem), nameof(KingdomRemovePrefix)));
                    ExtLog.Info("CentralArmy: 已挂 KingdomManager.removeObject（移除王国前把残留单位改籍野人国，防悬空 kingdom NRE）");
                }

                // 2026-12-24 报错修：悬空单位可能在本帧巡检之后才出现，等下一轮 20 帧巡检已来不及。
                // 在三个最初报错入口前即时自愈；不改原版主体逻辑，只拦/修不合法的 Actor。
                MethodInfo look = typeof(Actor).GetMethod("isAllowedToLookForEnemies",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (look != null)
                {
                    pHarmony.Patch(look, prefix: new HarmonyMethod(typeof(CentralArmySystem), nameof(AllowedLookPrefix)));
                    ExtLog.Info("DanglingActorGuard: 已挂 Actor.isAllowedToLookForEnemies");
                }
                else ExtLog.Warn("DanglingActorGuard: 未找到 Actor.isAllowedToLookForEnemies");

                Type chunkType = typeof(Actor).Assembly.GetType("ChunkObjectContainer");
                MethodInfo addActor = chunkType != null ? chunkType.GetMethod("addActor",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                if (addActor != null)
                {
                    pHarmony.Patch(addActor, prefix: new HarmonyMethod(typeof(CentralArmySystem), nameof(ChunkAddActorPrefix)));
                    ExtLog.Info("DanglingActorGuard: 已挂 ChunkObjectContainer.addActor");
                }
                else ExtLog.Warn("DanglingActorGuard: 未找到 ChunkObjectContainer.addActor");

                Type layerType = typeof(Actor).Assembly.GetType("UnitLayer");
                MethodInfo dirty = layerType != null ? layerType.GetMethod("UpdateDirty",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                if (dirty != null)
                {
                    pHarmony.Patch(dirty, prefix: new HarmonyMethod(typeof(CentralArmySystem), nameof(BeforeUnitLayerDirty)));
                    ExtLog.Info("DanglingActorGuard: 已挂 UnitLayer.UpdateDirty（绘层前自愈存活悬空单位）");
                }
                else ExtLog.Warn("DanglingActorGuard: 未找到 UnitLayer.UpdateDirty");

                // 2026-12-26 报错实机：招安流寇国除后3艘Boats悬空，MapBox→SimObjectsZones.checkUnits→addUnit
                // 在检测 pActor.kingdom.isCiv()/asset 前就 NRE；UnitLayer守卫触发太晚。
                // 在区域重算的第一入口先做同一套安全改籍/回收，已有效的单位直接放行。
                Type zonesType = typeof(Actor).Assembly.GetType("SimObjectsZones");
                MethodInfo zonesAddUnit = zonesType != null ? zonesType.GetMethod("addUnit",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
                    new[] { typeof(Actor), typeof(WorldTile) }, null) : null;
                if (zonesAddUnit != null)
                {
                    pHarmony.Patch(zonesAddUnit, prefix: new HarmonyMethod(typeof(CentralArmySystem), nameof(BeforeZonesAddUnit)));
                    ExtLog.Info("DanglingActorGuard: 已挂 SimObjectsZones.addUnit（区域重算前回收/拦下悬空单位，防addUnit NRE）");
                }
                else ExtLog.Warn("DanglingActorGuard: 未找到 SimObjectsZones.addUnit");

                // 2026-12-26 实机：失国君主/流寇王被改籍nomads_human后残留王职行为，野人国竟建出苏州并成为“异常国家”。
                // 再在建城行为入口拦一道：只有非野、isCiv的王国君主可执行原版建城扩张；野人/动物/失效王国直接跳过。
                Type kingFoundType = typeof(Actor).Assembly.GetType("BehKingCheckNewCityFoundation");
                MethodInfo kingFoundExecute = kingFoundType != null ? kingFoundType.GetMethod("execute",
                    BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Actor) }, null) : null;
                if (kingFoundExecute != null)
                {
                    pHarmony.Patch(kingFoundExecute, prefix: new HarmonyMethod(typeof(CentralArmySystem), nameof(BeforeKingCheckNewCityFoundation)));
                    ExtLog.Info("CentralArmy: 已挂 BehKingCheckNewCityFoundation（野国/非文明不得建城，防nomads_human被立国）");
                }
                else ExtLog.Warn("CentralArmy: 未找到 BehKingCheckNewCityFoundation.execute");
            }
            catch (Exception e) { ExtLog.Warn("CentralArmy: updateCityStatus 挂载失败 " + e.Message); }
        }

        /// <summary>
        /// 2026-12-22：悬空王国巡检 —— 扫描所有单位：kingdom 为空或指向已销毁王国（data==null）→ 改籍野人国。
        ///   兜住 removeObject 之后仍残留的（如 招安国除/灭国后漏网）。
        /// </summary>
        internal static int RehomeDangling()
        {
            return RehomeDangling(false);
        }

        /// <summary>仅处理仍 isAlive 的悬空单位；绘层/守卫热路径用，避免反复改将死已死单位。</summary>
        internal static int RehomeLiveDangling()
        {
            return RehomeDangling(true);
        }

        private static int RehomeDangling(bool pAliveOnly)
        {
            int n = 0;
            try
            {
                if (World.world == null || World.world.units == null) return 0;
                List<Actor> all = World.world.units.getSimpleList();
                if (all != null)
                    for (int i = 0; i < all.Count; i++) { Actor a = all[i]; if (TryRehomeOneDangling(a, pAliveOnly)) n++; }
                if (!pAliveOnly) try
                {
                    List<Actor> dying = World.world.units.units_only_dying;
                    if (dying != null)
                        for (int i = 0; i < dying.Count; i++) { Actor a = dying[i]; if (TryRehomeOneDangling(a, false)) n++; }
                }
                catch { }
            }
            catch { }
            return n;
        }

        private static readonly FieldInfo _aliveField = typeof(NanoObject).GetField("_alive",
            BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>data/asset 已空的残破 Actor：不能走 setAlive(false)（会再读 data），直接清私有存活位。</summary>
        private static bool NeutralizeBrokenActor(Actor a)
        {
            try
            {
                if (a == null || _aliveField == null || !a.isAlive()) return false;
                _aliveField.SetValue(a, false);
                try { World.world.units.somethingChanged(); } catch { }
                return !a.isAlive();
            }
            catch { return false; }
        }

        private static bool TryRehomeOneDangling(Actor a, bool pAliveOnly)
        {
            try
            {
                if (a == null) return false;
                bool alive = false;
                try { alive = a.isAlive(); } catch { }
                if (pAliveOnly && !alive) return false;

                // 2026-12-24：上一版在 a.data==null 时直接 return，漏掉「data 已 Dispose 但仍 _alive=true」的僵尸单位；
                // 之后的 getID/isAllowedToLookForEnemies/UnitLayer 读 kingdom.data 会 NRE。清存活位使其退出存活循环。
                if (a.data == null || a.asset == null)
                {
                    if (!alive) return false;
                    bool done = NeutralizeBrokenActor(a);
                    if (done) ExtLog.Info("DanglingActorGuard: 残破单位（data/asset=null）→ 置为不存活，防悬空 NRE");
                    return done;
                }
                Kingdom kd = a.kingdom;
                if (kd != null && kd.data != null && kd.asset != null) return false;
                Kingdom wild = null;
                try { wild = World.world.kingdoms_wild.get(a.asset.kingdom_id_wild); } catch { }
                ExtLog.Info("CentralArmy: 悬空王国单位 [" + (a.name ?? "?") + "]（" + (kd == null ? "kingdom=null" : "原国已销毁") + "）→ 改籍野人国 [" + (wild != null ? (wild.name ?? "?") : "空") + "]");
                if (wild == null || wild.data == null) return false;
                // 2026-12-24：旧版只 joinKingdom(wild)，留着旧城/旧军引用；旧城/旧军的延迟清理会把已改籍者的 kingdom 再搞坏。
                // 先安全摘掉军籍/城籍，再入野人国；每一步独立兜底，kingdom 已 null 时不能走 removeFromPreviousFaction（王会读 kingdom）。
                if (alive)
                {
                    try { a.stopBeingWarrior(); } catch { }
                    try { if (a.army != null) a.setArmy(null); } catch { }
                    try { a.joinCity(null); } catch { }
                    // 2026-12-26：原流寇王等改籍野人后仍保留旧王务行为，曾在nomads_human建城。回收时清任务/AI，不赋予野人建国能力。
                    try { a.cancelAllBeh(); } catch { }
                }
                try { a.joinKingdom(wild); } catch { }
                return a.kingdom == wild;
            }
            catch { return false; }
        }

        /// <summary>入口前即时守卫：有效（有 data/asset 且 kingdom.data 有效）返 true 让原方法继续；否则先自愈。</summary>
        private static bool GuardActorAtEntry(Actor a)
        {
            try
            {
                if (a == null) return false;
                bool alive = false;
                try { alive = a.isAlive(); } catch { }
                if (!alive) return false;
                if (a.data == null || a.asset == null) { TryRehomeOneDangling(a, true); return false; }
                if (a.kingdom == null || a.kingdom.data == null || a.kingdom.asset == null)
                {
                    TryRehomeOneDangling(a, true);
                    if (a.kingdom == null || a.kingdom.data == null || a.kingdom.asset == null) return false;
                }
                return a.data != null && a.asset != null;
            }
            catch { return false; }
        }

        private static bool AllowedLookPrefix(Actor __instance, ref bool __result)
        {
            try
            {
                if (GuardActorAtEntry(__instance)) return true;
                __result = false;
                return false;
            }
            catch { __result = false; return false; }
        }

        private static bool ChunkAddActorPrefix(Actor pActor)
        {
            try { return GuardActorAtEntry(pActor); }
            catch { return false; }
        }

        /// <summary>SimObjectsZones.addUnit(Actor,WorldTile) Prefix：原版会在 pActor.kingdom.isCiv() 处解引用失效王国。先修复/拦下。</summary>
        private static bool BeforeZonesAddUnit(Actor pActor)
        {
            try { return GuardActorAtEntry(pActor); }
            catch { return false; }
        }

        /// <summary>野国/非文明王不得执行原版建国扩张；有效文明君主（农耕/游牧/商业）照常。</summary>
        private static bool BeforeKingCheckNewCityFoundation(Actor pActor)
        {
            try
            {
                if (pActor == null || pActor.data == null || pActor.asset == null) return false;
                Kingdom k = pActor.kingdom;
                if (k == null || k.data == null || k.asset == null) return false;
                if (k.wild) return false;
                if (!k.isCiv()) return false;
                return true;
            }
            catch { return false; }
        }

        private static int _layerGuardFrame = -1;
        private static void BeforeUnitLayerDirty()
        {
            try
            {
                int f = 0; try { f = UnityEngine.Time.frameCount; } catch { }
                if (f == _layerGuardFrame) return;
                _layerGuardFrame = f;
                int n = RehomeLiveDangling();
                if (n > 0) ExtLog.Info("DanglingActorGuard: UnitLayer 绘层前即时回收 " + n + " 个存活悬空单位");
            }
            catch { }
        }

        /// <summary>2026-12-22：王国移除前，把所有仍指向它的单位（活着的 + 将死的 + 船）改籍野人国，别留悬空 kingdom。</summary>
        private static void KingdomRemovePrefix(Kingdom __instance)
        {
            try
            {
                if (__instance == null || World.world == null || World.world.units == null) return;
                List<Actor> all = World.world.units.getSimpleList();
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        Actor a = all[i];
                        if (a == null || a.data == null || a.asset == null) continue;
                        if (a.kingdom != __instance) continue;
                        Kingdom wild = null;
                        try { wild = World.world.kingdoms_wild.get(a.asset.kingdom_id_wild); } catch { }
                        if (wild == null || wild.data == null) continue;
                        bool alive = false; try { alive = a.isAlive(); } catch { }
                        if (alive)
                        {
                            try { if (a.kingdom == __instance) a.removeFromPreviousFaction(); } catch { }   // 解甲/离城（含船长、王）
                            try { a.cancelAllBeh(); } catch { }   // 清残留王职/任务，改籍野人后不再执行建国
                        }
                        try { a.joinKingdom(wild); } catch { }
                    }
                }
                try
                {
                    List<Actor> dying = World.world.units.units_only_dying;
                    if (dying != null)
                    {
                        for (int i = 0; i < dying.Count; i++)
                        {
                            Actor a = dying[i];
                            if (a == null || a.data == null || a.asset == null || a.kingdom != __instance) continue;
                            Kingdom wild = null;
                            try { wild = World.world.kingdoms_wild.get(a.asset.kingdom_id_wild); } catch { }
                            if (wild != null && wild.data != null) { try { a.joinKingdom(wild); } catch { } }
                        }
                    }
                }
                catch { }
                try
                {
                    int remain = 0;
                    List<Actor> chk = World.world.units.getSimpleList();
                    if (chk != null)
                        for (int i = 0; i < chk.Count; i++) { Actor a = chk[i]; if (a != null && a.data != null && a.kingdom == __instance) remain++; }
                    if (remain > 0) ExtLog.Info("CentralArmy: removeObject [" + (__instance.name ?? "?") + "] 后仍有 " + remain + " 人挂旧国（改籍失败）");
                }
                catch { }
            }
            catch { }
        }

        /// <summary>王国 original_actor_asset 为空时兜底：用国王的 ActorAsset，再不行用 human。</summary>
        private static bool FounderSpeciesPrefix(Kingdom __instance, ref ActorAsset __result)
        {
            try
            {
                if (__instance == null || __instance.data == null) return true;
                string id = __instance.data.original_actor_asset;
                if (!string.IsNullOrEmpty(id)) return true;
                ActorAsset fb = null;
                try { Actor kg = __instance.king; if (kg != null && kg.asset != null) fb = kg.asset; } catch { }
                if (fb == null) { try { fb = AssetManager.actor_library.get("human"); } catch { } }
                __result = fb;
                return false;
            }
            catch { return true; }
        }

        internal static void Tick()
        {
            try
            {
                if (World.world == null || World.world.armies == null || World.world.units == null ||
                    World.world.kingdoms == null) return;
                if (!ReferenceEquals(_worldRef, World.world))
                {
                    _worldRef = World.world;
                    _lastYear = int.MinValue;
                }
                MaintainCentral();
                CampaignTick();          // 2026-12-22 P2 出征：行进/接敌/班师状态机（每帧；无出征时只扫一下军队表）
                AnnualOnYearChange();
            }
            catch { }
        }

        /// <summary>地方军削减：有中央军的农耕国 → 该城 warrior_slots ×0.75（下限 2）。</summary>
        private static void CityStatusPostfix(City __instance)
        {
            try
            {
                if (__instance == null || __instance.data == null || __instance.status == null) return;
                Kingdom k = __instance.kingdom;
                if (k == null || k.data == null) return;
                if (!HasCentral(k)) return;
                StateKind kind;
                try { kind = StateKindSystem.GetKind(k); } catch { return; }
                if (kind != StateKind.Agrarian) return;
                try { if (StateKindSystem.GetCityKind(__instance) == StateKind.Stronghold) return; } catch { }   // 据点驻军名额不削（≥20 是 Stronghold 的约定）
                CityStatus st = __instance.status;
                int slots = st.warrior_slots;
                if (slots <= 2) return;
                int cut = (int)Math.Floor(slots * LocalCutRatio);
                if (cut < 2) cut = 2;
                if (cut < slots) st.warrior_slots = cut;
            }
            catch { }
        }

        // ══════════════════════ 年检 ══════════════════════

        private static void AnnualOnYearChange()
        {
            int year = 0; try { year = Date.getCurrentYear(); } catch { }
            if (year <= 0) return;
            if (year == _lastYear) return;
            if (_lastYear == int.MinValue) { _lastYear = year; return; }   // 首次只记年，等跨年再检
            _lastYear = year;
            Annual(year);
        }

        internal static void Annual(int pYear)
        {
            try
            {
                List<Kingdom> list = World.world.kingdoms.list;
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    Kingdom k = list[i];
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }
                    try
                    {
                        bool has = HasCentral(k);
                        string why = "";
                        bool eligible = IsEligible(k, pYear, out why);
                        if (!eligible)
                        {
                            if (has)
                            {
                                Army a = FindCentral(k);
                                if (a != null) Abolish(k, a, "不再符合条件：" + why, pYear, true);
                            }
                            continue;
                        }
                        if (!has) { TryEstablish(k, pYear); continue; }
                        List<Army> cents = FindAllCentral(k);
                        if (cents.Count == 0) { TryEstablish(k, pYear); continue; }
                        Army cur = cents[0];
                        for (int ci = 1; ci < cents.Count; ci++)
                        {
                            // 2026-12-22：旧档/异常产生的重复中央军（如校尉被掠走→FindCentral 误判→又建一支）→ 只留第一支
                            try { Abolish(k, cents[ci], "重复中央军", pYear, false); } catch { }
                        }
                        Maintain(k, cur, pYear);
                        Army after = FindCentral(k);
                        if (after != null) TryStartCampaign(k, after, pYear);
                    }
                    catch (Exception e) { ExtLog.Debug("CentralArmy.AnnualOne: " + e.Message); }
                }
            }
            catch { }
        }

        private static bool IsEligible(Kingdom k, int pYear) { string why; return IsEligible(k, pYear, out why); }

        private static bool IsEligible(Kingdom k, int pYear, out string pWhy)
        {
            pWhy = "";
            try
            {
                if (k == null || k.data == null) { pWhy = "国不存在"; return false; }
                try { if (k.isRekt() || !k.isAlive()) { pWhy = "国已亡"; return false; } } catch { pWhy = "国已亡"; return false; }
                StateKind kind;
                try { kind = StateKindSystem.GetKind(k); } catch { pWhy = "国体未知"; return false; }
                if (kind != StateKind.Agrarian) { pWhy = "非农耕国（" + kind + "）"; return false; }
                // 城数：只数「非据点」的正式城（据点驻军走 Stronghold 系统，不算地方军 / 不参与中央军定额）
                int cities = 0;
                try
                {
                    List<City> cs = k.cities;
                    if (cs != null)
                    {
                        for (int i = 0; i < cs.Count; i++)
                        {
                            City c = cs[i];
                            if (c == null || c.data == null) continue;
                            try { if (c.isRekt() || !c.isAlive()) continue; } catch { continue; }
                            StateKind ck;
                            try { ck = StateKindSystem.GetCityKind(c); } catch { ck = StateKind.Agrarian; }
                            if (ck == StateKind.Stronghold) continue;
                            cities++;
                        }
                    }
                }
                catch { }
                if (cities < MinCities) { pWhy = "城 " + cities + "<" + MinCities; return false; }
                int pop = 0; try { pop = k.getPopulationPeople(); } catch { }
                if (pop < MinPopulation) { pWhy = "人口 " + pop + "<" + MinPopulation; return false; }
                bool hasCap = false; try { hasCap = k.hasCapital(); } catch { }
                if (!hasCap) { pWhy = "无都城"; return false; }
                int first = -1;
                try
                {
                    Chinese_Name.debug.CountryRecord rec;
                    if (Chinese_Name.debug.LineageLedger.TryGetCountry(k.getID(), out rec) && rec != null)
                    {
                        first = rec.firstSeenYear;
                        if (first < 0 && rec.Current() != null) first = rec.Current().foundedYear;
                    }
                }
                catch { }
                if (first < 0 || pYear - first < MinFoundedYears)
                {
                    pWhy = "立国 " + (first < 0 ? "?" : (pYear - first).ToString()) + "年<" + MinFoundedYears + "年";
                    return false;
                }
                return true;
            }
            catch { pWhy = "异常"; return false; }
        }

        // ══════════════════════ 成立 ══════════════════════

        private static string SafeName(object o, string pFallback = "?")
        {
            try { string n = o is City ? ((City)o).name : (o is Actor ? ((Actor)o).name : null); return string.IsNullOrEmpty(n) ? pFallback : n; }
            catch { return pFallback; }
        }

        private static int CountAttached(Army pArmy)
        {
            int n = 0;
            try
            {
                List<Actor> all = World.world.units.getSimpleList();
                for (int i = 0; i < all.Count; i++)
                {
                    Actor x = all[i];
                    if (x == null || x.data == null || x.army != pArmy) continue;
                    bool alive = false; try { alive = x.isAlive(); } catch { }
                    if (alive) n++;
                }
            }
            catch { }
            return n;
        }

        private static int ComputeQuota(Kingdom k)
        {
            int S = 0;
            try
            {
                List<City> cs = k.cities;
                if (cs != null)
                {
                    for (int i = 0; i < cs.Count; i++)
                    {
                        City c = cs[i];
                        if (c == null || c.data == null) continue;
                        try { if (c.isRekt() || !c.isAlive()) continue; } catch { continue; }
                        try { if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue; } catch { }   // 据点驻军不计入地方军兵额
                        try { S += c.getMaxWarriors(); } catch { }
                    }
                }
            }
            catch { }
            if (S <= 0) return 0;
            int q = (int)Math.Ceiling(S * QuotaRatio);
            if (q < QuotaMin) q = QuotaMin;
            if (q > QuotaMax) q = QuotaMax;
            int pop = 0; try { pop = k.getPopulationPeople(); } catch { }
            int pc = (int)Math.Ceiling(pop * QuotaPopRatio);
            if (pc > 0 && q > pc) q = pc;
            if (q < 1) q = 1;
            return q;
        }

        /// <summary>选武将（校尉）：只从「直属/藩属」城市里挑 warfare 最高（羁縻不抽；排除有职务的：国君/太守/都尉/队长）。</summary>
        private static Actor PickOfficer(Kingdom k)
        {
            Actor best = null; double bestScore = -1.0;
            try
            {
                List<Actor> all = World.world.units.getSimpleList();
                for (int i = 0; i < all.Count; i++)
                {
                    Actor a = all[i];
                    if (a == null || a.data == null || a.asset == null) continue;
                    if (!a.isAlive() || a.asset.is_boat || a.isBaby()) continue;
                    if (a.kingdom != k || !a.isKingdomCiv()) continue;
                    if (!a.isAdult()) continue;
                    City ac = null; try { ac = a.city; } catch { }
                    if (!IsDrawableCity(ac)) continue;     // 2026-12-22：校尉也只从 直属/藩属 抽，羁縻/据点不可抽
                    if (HasOffice(a)) continue;            // 有职务（国君/太守/都尉/队长）不抽
                    double w = 0; try { w = a.stats["warfare"]; } catch { }
                    if (w > bestScore) { bestScore = w; best = a; }
                }
            }
            catch { }
            return best;
        }

        /// <summary>2026-12-22：可被中央军抽调的城市 = 直属或藩属的正式城（羁縻不可抽；据点不算）。</summary>
        private static bool IsDrawableCity(City c)
        {
            try
            {
                if (c == null || c.data == null) return false;
                if (c.isRekt() || !c.isAlive()) return false;
                if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) return false;
                CityTier tier = CityTierSystem.GetTier(c);
                return tier == CityTier.Direct || tier == CityTier.Vassal;
            }
            catch { return false; }
        }

        /// <summary>2026-12-22「有职务的」：国君（含皇帝）、太守/城主、在任都尉、军队队长。</summary>
        private static bool HasOffice(Actor x)
        {
            try
            {
                if (x == null || x.data == null) return true;
                if (x.isKing() || x.isCityLeader()) return true;
                try { if (Chinese_Name.lineage.MilitaryOfficerService.IsCurrent(x)) return true; } catch { }
                try { if (x.isArmyGroupLeader()) return true; } catch { }
                return false;
            }
            catch { return true; }
        }

        /// <summary>
        /// 2026-12-22 用户定：中央军抽调（成立 / 年检补员 / 校尉）—— 只从 **直属 + 藩属** 城市（非据点）里抽，
        /// **按战斗力（warfare）从高到低**，**排除有职务的**（国君/太守/都尉/队长），**羁縻城市一个不抽**。
        /// 兵源池：各城 主军成员、无军战士、成年居民；旁路/招安军 成员不抽。
        /// 抽中者：改籍都城 → 不是战士则征兵（makeWarrior）→ 入中央军。
        /// </summary>
        private static int DrawStrongest(Kingdom k, Army pCentral, City pCapital, int pNeed, out int pWarriors, out int pCivilians)
        {
            pWarriors = 0; pCivilians = 0;
            int got = 0;
            if (pNeed <= 0 || k == null || pCentral == null || pCentral.data == null || pCapital == null || pCapital.data == null) return 0;
            try
            {
                var cands = new List<Actor>();
                List<Actor> all = World.world.units.getSimpleList();
                for (int i = 0; i < all.Count; i++)
                {
                    Actor x = all[i];
                    if (x == null || x.data == null || x.asset == null) continue;
                    if (!x.isAlive() || x.asset.is_boat || x.isBaby()) continue;
                    if (x.kingdom != k || x.city == null) continue;
                    if (!x.isKingdomCiv()) continue;
                    if (!x.isAdult()) continue;
                    if (x.army == pCentral) continue;
                    City c = x.city;
                    if (!IsDrawableCity(c)) continue;          // 直属/藩属 才抽；羁縻、据点不抽
                    if (HasOffice(x)) continue;                // 有职务不抽
                    if (x.army != null)
                    {
                        if (x.army != c.army) continue;        // 只从 主军（地方军）抽；旁路/招安军/中央军 不碰
                        Actor capA = null; try { capA = c.army.getCaptain(); } catch { }
                        if (capA != null && ReferenceEquals(x, capA)) continue;
                    }
                    cands.Add(x);
                }
                cands.Sort(delegate (Actor a, Actor b)
                {
                    double wa = 0, wb = 0;
                    try { wa = a.stats["warfare"]; } catch { }
                    try { wb = b.stats["warfare"]; } catch { }
                    return wb.CompareTo(wa);
                });
                for (int i = 0; i < cands.Count && got < pNeed; i++)
                {
                    Actor x = cands[i];
                    bool wasWarrior = false; try { wasWarrior = x.isWarrior(); } catch { }
                    City from = null; try { from = x.city; } catch { }
                    try { if (from != null && from != pCapital) x.joinCity(pCapital); } catch { }
                    if (!wasWarrior) { try { pCapital.makeWarrior(x); } catch { } }
                    try { x.setArmy(pCentral); } catch { }
                    if (x.army == pCentral) { got++; if (wasWarrior) pWarriors++; else pCivilians++; }
                }
            }
            catch { }
            return got;
        }

        private static Actor PickFromMembers(Army pArmy)
        {
            Actor best = null; double bestScore = -1.0;
            try
            {
                List<Actor> all = World.world.units.getSimpleList();
                for (int i = 0; i < all.Count; i++)
                {
                    Actor a = all[i];
                    if (a == null || a.data == null || a.asset == null) continue;
                    if (a.army != pArmy) continue;
                    if (!a.isAlive() || a.asset.is_boat || a.isBaby()) continue;
                    if (!a.isKingdomCiv()) continue;
                    if (a.isKing() || a.isCityLeader()) continue;
                    double w = 0; try { w = a.stats["warfare"]; } catch { }
                    if (w > bestScore) { bestScore = w; best = a; }
                }
            }
            catch { }
            return best;
        }

        /// <summary>成立当年：从各城主军抽 25%（每城至少 1 人，不动队长），改籍都城 → 入中央军。</summary>
        private static int DrawFromLocalArmies(Kingdom k, Army pCentral, City pCapital, int pQuota, Actor pOfficer)
        {
            int got = 0;
            try
            {
                List<City> cs = k.cities;
                if (cs == null) return 0;
                for (int ci = 0; ci < cs.Count; ci++)
                {
                    if (CountAttached(pCentral) >= pQuota) break;
                    City c = cs[ci];
                    if (c == null || c.data == null || c == pCapital) continue;
                    try { if (c.isRekt() || !c.isAlive()) continue; } catch { continue; }
                    try { if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue; } catch { }
                    Army ca = null; try { ca = c.army; } catch { }
                    if (ca == null || ca.data == null || ca.isRekt() || !ca.isAlive()) continue;
                    int cnt = 0; try { cnt = ca.countUnits(); } catch { }
                    if (cnt <= 1) continue;
                    int take = Math.Max(1, (int)Math.Floor(cnt * 0.25));
                    if (take > cnt - 1) take = cnt - 1;
                    if (take <= 0) continue;
                    Actor capA = null; try { capA = ca.getCaptain(); } catch { }
                    var snapshot = new List<Actor>(ca.units);
                    for (int i = 0; i < snapshot.Count && take > 0 && CountAttached(pCentral) < pQuota; i++)
                    {
                        Actor x = snapshot[i];
                        if (x == null || x.data == null || x.asset == null) continue;
                        if (!x.isAlive() || x.asset.is_boat) continue;
                        if (x.army != ca) continue;
                        if (x == capA || x == pOfficer) continue;
                        if (x.isKing() || x.isCityLeader()) continue;
                        try { x.joinCity(pCapital); } catch { }
                        try { x.setArmy(pCentral); } catch { }
                        if (x.army == pCentral) { got++; take--; }
                    }
                }
            }
            catch { }
            return got;
        }

        private static bool CanJoinCentral(Actor x, Kingdom k, City pCapital, bool pWantCivilian)
        {
            try
            {
                if (x == null || x.data == null || x.asset == null) return false;
                if (!x.isAlive() || x.asset.is_boat || x.isBaby()) return false;
                if (x.kingdom != k || x.city != pCapital) return false;
                if (x.army != null) return false;
                if (x.isKing() || x.isCityLeader()) return false;
                if (!x.isKingdomCiv()) return false;
                if (!x.isAdult()) return false;
                if (pWantCivilian) { if (x.isWarrior()) return false; }
                else { if (!x.isWarrior()) return false; }
                return true;
            }
            catch { return false; }
        }

        /// <summary>给中央军补 pNeed 人：首都无军战士 → 首都成年居民（征新兵）→ （可选）各城主军超过 warrior_slots 的部分。</summary>
        private static int FillCentral(Kingdom k, Army pCentral, City pCapital, int pNeed, bool pAllowExcess)
        {
            int got = 0;
            if (pNeed <= 0 || pCapital == null || pCapital.data == null || pCapital.isRekt()) return 0;
            try
            {
                List<Actor> all = World.world.units.getSimpleList();
                // 1) 首都 无军战士
                for (int i = 0; i < all.Count && got < pNeed; i++)
                {
                    Actor x = all[i];
                    if (!CanJoinCentral(x, k, pCapital, false)) continue;
                    try { x.setArmy(pCentral); if (x.army == pCentral) got++; } catch { }
                }
                // 2) 首都 成年居民 → 征为新兵
                for (int i = 0; i < all.Count && got < pNeed; i++)
                {
                    Actor x = all[i];
                    if (!CanJoinCentral(x, k, pCapital, true)) continue;
                    try { pCapital.makeWarrior(x); x.setArmy(pCentral); if (x.army == pCentral) got++; } catch { }
                }
                // 3) 各城主军 超过 warrior_slots 的部分
                if (pAllowExcess && got < pNeed)
                {
                    List<City> cs = k.cities;
                    if (cs != null)
                    {
                        for (int ci = 0; ci < cs.Count && got < pNeed; ci++)
                        {
                            City c = cs[ci];
                            if (c == null || c.data == null || c == pCapital) continue;
                            try { if (c.isRekt() || !c.isAlive()) continue; } catch { continue; }
                            try { if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue; } catch { }
                            Army ca = null; try { ca = c.army; } catch { }
                            if (ca == null || ca.data == null || ca.isRekt() || !ca.isAlive()) continue;
                            int slots = 0; try { slots = c.status != null ? c.status.warrior_slots : 0; } catch { }
                            int cnt = 0; try { cnt = ca.countUnits(); } catch { }
                            int excess = cnt - slots;
                            if (excess <= 0) continue;
                            Actor capA = null; try { capA = ca.getCaptain(); } catch { }
                            var snapshot = new List<Actor>(ca.units);
                            for (int i = 0; i < snapshot.Count && excess > 0 && got < pNeed; i++)
                            {
                                Actor x = snapshot[i];
                                if (x == null || x.data == null || x.asset == null) continue;
                                if (!x.isAlive() || x.asset.is_boat) continue;
                                if (x.army != ca || x == capA) continue;
                                if (x.isKing() || x.isCityLeader()) continue;
                                try { x.joinCity(pCapital); } catch { }
                                try { x.setArmy(pCentral); } catch { }
                                if (x.army == pCentral) { got++; excess--; }
                            }
                        }
                    }
                }
            }
            catch { }
            return got;
        }

        private static void TryEstablish(Kingdom k, int pYear)
        {
            try
            {
                if (k == null || k.data == null) return;
                City cap = null; try { cap = k.capital; } catch { }
                if (cap == null || cap.data == null) return;
                try { if (cap.isRekt() || !cap.isAlive()) return; } catch { return; }
                int Q = ComputeQuota(k);
                if (Q <= 0) return;
                Actor officer = PickOfficer(k);
                if (officer == null) return;

                Army central = null;
                try { central = AuxArmySystem.CreateAuxArmy(cap, officer, KindValue); }
                catch (Exception e) { ExtLog.Warn("CentralArmy: CreateAuxArmy 失败 " + e.Message); }
                if (central == null) return;

                long cid = central.getID();
                try
                {
                    k.data.set(KeyCentralId, cid);
                    k.data.set(KeyCentralSince, pYear);
                    k.data.set(KeyCentralOfficerId, officer.getID());
                    k.data.set(KeyCentralOfficerName, officer.name ?? string.Empty);
                }
                catch { }

                string suffix = ArmySuffixes[UnityEngine.Random.Range(0, ArmySuffixes.Length)];
                string armyName = (k.name ?? "国") + suffix;
                try { central.setName(armyName, true); central.data.custom_name = true; central.data.past_names = null; } catch { }
                try { Chinese_Name.lineage.ArmyHistoryService.ObserveRenamed(central); } catch { }   // 军志/账本里的军名改成军号（建旁路时记的是自动名）
                try { central.data.set(AuxArmySystem.KeyAuxStrength, Q); } catch { }
                try { if (officer.city != cap) officer.joinCity(cap); } catch { }
                try { Chinese_Name.lineage.ArmyHistoryService.ObserveCreated(central); } catch { }
                try { Chinese_Name.lineage.ArmyHistoryService.ObserveAffiliation(central); } catch { }

                // 2026-12-22：成立抽调 = 只从「直属/藩属」城市按战斗力最强挑（排除有职务的；羁縻不抽）。
                int have = CountAttached(central);
                int dw = 0, dc = 0;
                int drawn = 0;
                if (have < Q) drawn = DrawStrongest(k, central, cap, Q - have, out dw, out dc);
                int total = CountAttached(central);

                try
                {
                    Chinese_Name.debug.LineageLedger.AddAnnalEventForKingdom(k, pYear,
                        "置中央军「" + armyName + "」，定额" + Q + "人，驻都城" + SafeName(cap) + "，以" + (officer.name ?? "?") + "为中军校尉。");
                }
                catch { }
                try { Ext1Chronicle.RecordDeed(officer.getID(), officer.name ?? "?", k, cap, "office", "任中央军「" + armyName + "」校尉"); } catch { }

                ExtLog.Info("CentralArmy: 置中央军 [" + armyName + "] id=" + cid + " 国=[" + (k.name ?? "?") + "] 定额 " + Q +
                            " 现 " + total + "（直属/藩属按战力抽调 战士 " + dw + " + 新兵 " + dc + "，共 " + drawn + "）校尉=" + (officer.name ?? "?") +
                            "；地方 warrior_slots ×0.75");
            }
            catch (Exception e) { ExtLog.Warn("CentralArmy: 置中央军异常 " + e.Message); }
        }

        // ══════════════════════ 每年维护 ══════════════════════

        private static void Maintain(Kingdom k, Army a, int pYear)
        {
            string nm = a.name ?? "?";
            int count = CountAttached(a);
            int Q = 0; try { a.data.get(AuxArmySystem.KeyAuxStrength, out Q, 0); } catch { }
            if (Q <= 0) { Q = ComputeQuota(k); try { a.data.set(AuxArmySystem.KeyAuxStrength, Q); } catch { } }

            if (count <= 3)
            {
                Abolish(k, a, "人 " + count + " ≤3", pYear, true);
                return;
            }
            if (count < Q && GetPhase(a) == PhaseIdle)   // 2026-12-22：出征/班师途中不补员（回京次年再补满）；常饷/校尉照旧
            {
                City cap = null; try { cap = k.capital; } catch { }
                int dw = 0, dc = 0;
                int got = DrawStrongest(k, a, cap, Q - count, out dw, out dc);
                ExtLog.Info("CentralArmy: 中央军 [" + nm + "] 年检（" + pYear + " 年终）：人 " + count + " < 定额 " + Q +
                            " → 补员 " + got + "/" + (Q - count) + "（直属/藩属按战力：战士 " + dw + "、新兵 " + dc + "）→ 现 " + (count + got) +
                            (got < Q - count ? "（候补不足，只补到 " + (count + got) + "）" : ""));
            }

            // 校尉缺位 → 从成员里选（warfare 最高）
            bool hasCap = false; try { hasCap = a.hasCaptain(); } catch { }
            if (!hasCap)
            {
                Actor p = PickFromMembers(a);
                if (p != null)
                {
                    try { a.setCaptain(p, false); UpdateOfficer(k, p); } catch { }
                    try { Chinese_Name.debug.LineageLedger.AddAnnalEventForKingdom(k, pYear, "中央军「" + nm + "」校尉缺位，" + (p.name ?? "?") + " 继任。"); } catch { }
                    try { Ext1Chronicle.RecordDeed(p.getID(), p.name ?? "?", k, null, "office", "继任中央军「" + nm + "」校尉"); } catch { }
                    ExtLog.Info("CentralArmy: 中央军 [" + nm + "] 校尉缺位 → " + (p.name ?? "?") + " 继任");
                }
            }

            PayUpkeep(k, a, pYear, nm);
        }

        private static void UpdateOfficer(Kingdom k, Actor pActor)
        {
            try
            {
                if (k == null || k.data == null || pActor == null || pActor.data == null) return;
                k.data.set(KeyCentralOfficerId, pActor.getID());
                k.data.set(KeyCentralOfficerName, pActor.name ?? string.Empty);
            }
            catch { }
        }

        /// <summary>中央军常饷：每年 人数×0.20 gold；粮抵≤90%；余从国库→城金（每城留 5）；欠 → 每缺 5 gold 逃兵 1 人。</summary>
        private static void PayUpkeep(Kingdom k, Army a, int pYear, string pName)
        {
            try
            {
                int count = CountAttached(a);
                if (count <= 0) return;
                int fee = (int)Math.Ceiling(count * UpkeepPerHead);
                if (fee <= 0) return;

                // 2026-12-25 全物财政：中央军常饷从财政信用支付，国库/城账实付部分全部回到本国居民账户；
                // 不再拿实体粮和实体金币当一次性开销销毁。缺款仍按原规则逃兵。
                int taken = 0;
                try { taken = ZongFaZhiExt.Economy.FiscalCreditSystem.PayNationalExpense(k, fee, UpkeepKeepPerCity, "常饷"); } catch { taken = 0; }
                int shortfall = fee - taken;
                int deserters = 0;
                if (shortfall > 0)
                {
                    int want = shortfall / UpkeepDesertPerGold;
                    deserters = DemoteCentral(k, a, want);
                }
                // 2026-12-29 财政硬后果：当年新缺饷已按原规则逃兵；未清新旧欠账还令中央军来年继续流失。
                int oldArrearsDeserters = 0;
                try
                {
                    int rate = ZongFaZhiExt.Economy.FiscalArrearsLedger.ArmyAttritionPermille(k);
                    int remaining = Math.Max(0, count - deserters);
                    if (rate > 0 && remaining > 0)
                    {
                        int wantOld = Math.Max(1, (int)Math.Ceiling(remaining * rate / 1000.0));
                        oldArrearsDeserters = DemoteCentral(k, a, wantOld);
                        ZongFaZhiExt.Economy.FiscalArrearsLedger.ArmyDesertersThisYear += oldArrearsDeserters;
                        // Only actual demotions enter history; the computed risk alone writes nothing.
                        ZongFaZhiExt.Economy.FiscalArrearsLedger.NoteOldArrearsDeserters(k, pYear, oldArrearsDeserters);
                    }
                }
                catch { oldArrearsDeserters = 0; }
                ExtLog.Info("CentralArmy: [" + (k.name ?? "?") + "] 常饷 " + fee + " 财政信用（" + count + " 人）→ 实付并回流居民 " + taken +
                            (shortfall > 0 ? "；缺 " + shortfall + " → 逃兵 " + deserters : "") +
                            (oldArrearsDeserters > 0 ? "；旧欠账续逃兵 " + oldArrearsDeserters : ""));
            }
            catch { }
        }

        private static int DemoteCentral(Kingdom k, Army pArmy, int pWant)
        {
            int done = 0;
            if (pWant <= 0) return 0;
            try
            {
                Actor cap = null; try { cap = pArmy.getCaptain(); } catch { }
                List<Actor> all = World.world.units.getSimpleList();
                for (int i = 0; i < all.Count && done < pWant; i++)
                {
                    Actor x = all[i];
                    if (x == null || x.data == null || x.army != pArmy) continue;
                    if (!x.isAlive() || x == cap) continue;
                    try { x.stopBeingWarrior(); done++; } catch { }
                }
            }
            catch { }
            return done;
        }

        private static void Abolish(Kingdom k, Army a, string pReason, int pYear, bool pAnnal)
        {
            string nm = "?";
            try { if (a != null) nm = a.name ?? "?"; } catch { }
            try { if (a != null) _campaigns.Remove(a.getID()); } catch { }
            try { if (a != null) AuxArmySystem.DisbandAuxArmy(a); } catch { }
            try { if (a != null) World.world.armies.removeObject(a); } catch { }
            if (k != null && k.data != null)
            {
                try
                {
                    k.data.set(KeyCentralId, -1L);
                    k.data.set(KeyCentralOfficerId, -1L);
                    k.data.set(KeyCentralOfficerName, string.Empty);
                }
                catch { }
                try { if (k.cities != null) for (int i = 0; i < k.cities.Count; i++) { City c = k.cities[i]; if (c != null) c.setStatusDirty(); } } catch { }
                if (pAnnal)
                {
                    try { Chinese_Name.debug.LineageLedger.AddAnnalEventForKingdom(k, pYear, "裁中央军「" + nm + "」（" + pReason + "）。"); } catch { }
                }
            }
            ExtLog.Info("CentralArmy: 中央军 [" + nm + "] 撤销建制（" + pReason + "，年 " + pYear + "）");
        }

        // ══════════════════════ 出征（P2，2026-12-22 用户全默认拍板） ══════════════════════
        //
        // 独立出征：中央军单独出师，地方主军/招安军留城；**不设 City.target_attack_zone**（那是全城的）。
        //   · 队长（校尉）由 DriveLeader 带路（ArmyFollowSystem.UpdatePrefix 先调它；返回 true → 本 tick 跳过原 AI）；
        //     队员仍由 ArmyFollowSystem 现有「跟随队长」逻辑跟。接敌后放开原版战斗。
        //   · 占城靠原版 finishCapture（中央军是 IsRegularArmy/IsAux → 同主军出征同一套）。
        //   · 每年跨年 TryStartCampaign：在战敌国正式城、同岛、距都城 ≤60、我 ≥ 守军+4；
        //     score = 守军×2 + 距离×0.15 − 故土 8。上次发令起 ≥2 年；在外最长 1 年。
        //   · 撤退：人 ≤3 / < max(4, ceil(Q×0.5)) / 在外满 1 年 / 都城告急或失 / 和议 / 目标城没了或易主 →
        //     目标被我占 → 「克城」→ 班师。接敌后 60 秒无战事 → 班师。
        //   · 出征中不补员；常饷照收；无开拔费。回京 → Idle（次年补员）。
        // 状态存 army.data：ext1_central_phase(0 驻京/1 出征/2 接敌/3 班师)、target_city、target_kingdom、order_year、
        //   last_order_year(国)、campaigns(次数)。读档直接按字段恢复。

        internal const string KeyPhase = "ext1_central_phase";
        internal const string KeyTargetCity = "ext1_central_target_city";
        internal const string KeyTargetKingdom = "ext1_central_target_kingdom";
        internal const string KeyOrderYear = "ext1_central_order_year";
        internal const string KeyLastOrderYear = "ext1_central_last_order_year";
        internal const string KeyCampaigns = "ext1_central_campaigns";

        private const int PhaseIdle = 0;
        private const int PhaseMarching = 1;
        private const int PhaseEngaged = 2;
        private const int PhaseReturning = 3;

        private const int CampaignIntervalYears = 2;      // 上次发令起 ≥2 年
        private const int CampaignMaxYears = 1;           // 在外最长 1 年
        private const int CampaignReturnMaxYears = 2;     // 班师最长 2 年（超时就地驻止）
        private const int CampaignMaxDist = 60;           // 同岛且距都城 ≤60 格
        private const double CampaignNeedRatio = 0.60;    // 出兵 ≥ max(6, ceil(Q×0.60))
        private const double CampaignRetreatRatio = 0.50; // 撤退线 < max(4, ceil(Q×0.50))
        private const int CampaignAdvantage = 4;          // 我 ≥ 守军 + 4
        private const double CampaignHomelandBonus = 8.0; // 收复故土
        private const double CampaignDefWeight = 2.0;
        private const double CampaignDistWeight = 0.15;
        private const double CampaignReachDist = 5.0;     // 距城心 ≤5 格视为抵近
        private const float CampaignNoFightSeconds = 60f;
        private const float CampaignStuckSeconds = 2.0f;
        private const int CampaignPathNodeCap = 15000;

        private sealed class CampaignRuntime
        {
            public List<WorldTile> path;
            public WorldTile pathTarget;
            public WorldTile lastTile;
            public float stuck;
            public float noFight;
            public float logAt = -999f;
        }

        private static readonly Dictionary<long, CampaignRuntime> _campaigns = new Dictionary<long, CampaignRuntime>();

        private static CampaignRuntime Rt(long pArmyId)
        {
            CampaignRuntime r;
            if (!_campaigns.TryGetValue(pArmyId, out r)) { r = new CampaignRuntime(); _campaigns[pArmyId] = r; }
            return r;
        }

        internal static int GetPhase(Army pArmy)
        {
            try { if (pArmy == null || pArmy.data == null) return 0; int v = 0; pArmy.data.get(KeyPhase, out v, 0); return v; }
            catch { return 0; }
        }

        private static void SetPhase(Army pArmy, int pPhase)
        {
            try { if (pArmy != null && pArmy.data != null) pArmy.data.set(KeyPhase, pPhase); } catch { }
        }

        private static long GetTargetCity(Army pArmy)
        {
            try { if (pArmy == null || pArmy.data == null) return -1L; long v = -1L; pArmy.data.get(KeyTargetCity, out v, -1L); return v; }
            catch { return -1L; }
        }

        private static long GetTargetKingdom(Army pArmy)
        {
            try { if (pArmy == null || pArmy.data == null) return -1L; long v = -1L; pArmy.data.get(KeyTargetKingdom, out v, -1L); return v; }
            catch { return -1L; }
        }

        private static int GetOrderYear(Army pArmy)
        {
            try { if (pArmy == null || pArmy.data == null) return -1; int v = -1; pArmy.data.get(KeyOrderYear, out v, -1); return v; }
            catch { return -1; }
        }

        private static int GetQuotaOf(Army pArmy)
        {
            try { if (pArmy == null || pArmy.data == null) return 0; int q = 0; pArmy.data.get(AuxArmySystem.KeyAuxStrength, out q, 0); return q; }
            catch { return 0; }
        }

        internal static bool IsCentralLeader(Actor pActor)
        {
            try
            {
                if (pActor == null || pActor.army == null) return false;
                if (!pActor.isArmyGroupLeader()) return false;
                return IsCentral(pActor.army);
            }
            catch { return false; }
        }

        private static bool InCombat(Actor pActor)
        {
            try
            {
                if (pActor == null) return false;
                if (pActor.has_attack_target) return true;
                if (pActor.hasTask())
                {
                    var task = pActor.ai.task;
                    if (task != null && task.in_combat) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool AnyInCombat(Army pArmy)
        {
            try
            {
                List<Actor> all = World.world.units.getSimpleList();
                for (int i = 0; i < all.Count; i++)
                {
                    Actor x = all[i];
                    if (x == null || x.data == null || x.army != pArmy) continue;
                    bool alive = false; try { alive = x.isAlive(); } catch { }
                    if (!alive) continue;
                    if (InCombat(x)) return true;
                }
            }
            catch { }
            return false;
        }

        private static double TileDist(WorldTile a, WorldTile b)
        {
            try { float dx = a.posV3.x - b.posV3.x, dy = a.posV3.y - b.posV3.y; return Math.Sqrt(dx * dx + dy * dy); }
            catch { return 9999.0; }
        }

        private static WorldTile GoalTile(Army pArmy, int pPhase)
        {
            try
            {
                if (pPhase == PhaseReturning)
                {
                    Kingdom k = OwnerKingdom(pArmy);
                    City cap = k != null ? k.capital : null;
                    if (cap != null && cap.data != null && !cap.isRekt()) return cap.getTile(false);
                    return null;
                }
                long tid = GetTargetCity(pArmy);
                if (tid < 0) return null;
                City t = World.world.cities.get(tid);
                if (t == null || t.data == null || t.isRekt()) return null;
                return t.getTile(false);
            }
            catch { return null; }
        }

        /// <summary>ArmyFollowSystem.UpdatePrefix 调：中央军队长 & 出征/班师中 & 未接敌 → 向目标走一步并接管本 tick AI。</summary>
        internal static bool DriveLeader(Actor pLeader)
        {
            try
            {
                if (pLeader == null || pLeader.army == null || pLeader.army.data == null) return false;
                Army a = pLeader.army;
                if (!IsCentral(a)) return false;
                int phase = GetPhase(a);
                if (phase != PhaseMarching && phase != PhaseReturning) return false;
                if (InCombat(pLeader)) return false;                 // 接敌 → 放回原版 AI（队长也打）
                WorldTile goal = GoalTile(a, phase);
                WorldTile cur = pLeader.current_tile;
                if (goal == null || cur == null) return false;
                if (TileDist(cur, goal) <= CampaignReachDist) return false;

                CampaignRuntime rt = Rt(a.getID());
                if (ReferenceEquals(rt.lastTile, cur)) rt.stuck += UnityEngine.Time.deltaTime;
                else { rt.lastTile = cur; rt.stuck = 0f; }

                bool needPath = rt.path == null || rt.path.Count == 0 || !ReferenceEquals(rt.pathTarget, goal) || rt.stuck > CampaignStuckSeconds;
                if (needPath)
                {
                    rt.path = FindPath(cur, goal);
                    rt.pathTarget = goal;
                    rt.stuck = 0f;
                }
                if (rt.path != null && rt.path.Count > 0)
                {
                    while (rt.path.Count > 0 && ReferenceEquals(rt.path[0], cur)) rt.path.RemoveAt(0);
                    if (rt.path.Count == 0) return false;
                    WorldTile nxt = rt.path[0];
                    if (nxt != null && Math.Abs(nxt.x - cur.x) <= 1 && Math.Abs(nxt.y - cur.y) <= 1)
                    {
                        try { pLeader.moveTo(nxt); } catch { }
                        return true;
                    }
                    rt.path = null;
                }
                WorldTile step = GreedyStep(cur, goal);
                if (step != null)
                {
                    try { pLeader.moveTo(step); } catch { }
                }
                return true;   // 接管：别让原版队长 idle 决策把队长带走
            }
            catch { return false; }
        }

        private static bool IsHighMountainTile(WorldTile t)
        {
            try { return t.main_type.rank_type == TileRank.High; } catch { return false; }
        }

        private static WorldTile GreedyStep(WorldTile pFrom, WorldTile pTo)
        {
            try
            {
                int dx = Math.Sign(pTo.x - pFrom.x); int dy = Math.Sign(pTo.y - pFrom.y);
                int[] ox = { dx, dx, 0, dx, 0, -dx, -dx, 0 };
                int[] oy = { dy, 0, dy, -dy, dy, dy, 0, -dy };
                WorldTile[,] map = World.world.tiles_map;
                if (map == null) return null;
                int w = map.GetLength(0), h = map.GetLength(1);
                for (int i = 0; i < ox.Length; i++)
                {
                    int nx = pFrom.x + ox[i], ny = pFrom.y + oy[i];
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                    WorldTile tt = map[nx, ny];
                    if (tt == null || tt.is_liquid || IsHighMountainTile(tt)) continue;
                    return tt;
                }
            }
            catch { }
            return null;
        }

        /// <summary>轻量 BFS（8 邻域）；只给中央军队长用（每国最多 1 支）。地图大/不可达 → 返回 null。</summary>
        private static List<WorldTile> FindPath(WorldTile pFrom, WorldTile pTo)
        {
            try
            {
                if (pFrom == null || pTo == null) return null;
                if (ReferenceEquals(pFrom, pTo)) return new List<WorldTile>();
                WorldTile[,] map = World.world.tiles_map;
                if (map == null) return null;
                int w = map.GetLength(0), h = map.GetLength(1);
                int sx = pFrom.x, sy = pFrom.y, tx = pTo.x, ty = pTo.y;
                if (sx < 0 || sy < 0 || tx < 0 || ty < 0 || sx >= w || sy >= h || tx >= w || ty >= h) return null;
                int s = sx * h + sy, t = tx * h + ty;
                var parent = new Dictionary<int, int>();
                var q = new Queue<int>();
                parent[s] = -1; q.Enqueue(s);
                int[] dxs = { 1, -1, 0, 0, 1, 1, -1, -1 };
                int[] dys = { 0, 0, 1, -1, 1, -1, 1, -1 };
                int expanded = 0; bool found = false;
                while (q.Count > 0 && expanded < CampaignPathNodeCap)
                {
                    int cur = q.Dequeue(); expanded++;
                    if (cur == t) { found = true; break; }
                    int cx = cur / h, cy = cur % h;
                    for (int i = 0; i < 8; i++)
                    {
                        int nx = cx + dxs[i], ny = cy + dys[i];
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                        WorldTile nt = map[nx, ny];
                        if (nt == null || nt.is_liquid || IsHighMountainTile(nt)) continue;
                        int ni = nx * h + ny;
                        if (parent.ContainsKey(ni)) continue;
                        parent[ni] = cur;
                        q.Enqueue(ni);
                    }
                }
                if (!found) return null;
                var path = new List<WorldTile>();
                int ci = t; int guard = 0;
                while (ci != s && ci >= 0 && guard++ < 20000)
                {
                    path.Add(map[ci / h, ci % h]);
                    int pc;
                    if (!parent.TryGetValue(ci, out pc)) break;
                    ci = pc;
                }
                path.Reverse();
                return path;
            }
            catch { return null; }
        }

        private static bool AtWar(Kingdom k)
        {
            try { if (World.world.wars.hasWars(k)) return true; } catch { }
            try { return EnemiesOf(k).Count > 0; } catch { }
            return false;
        }

        private static List<Kingdom> EnemiesOf(Kingdom k)
        {
            var res = new List<Kingdom>();
            try
            {
                HashSet<long> seen = new HashSet<long>();
                foreach (War w in k.getWars(false))
                {
                    if (w == null || w.hasEnded()) continue;
                    try { foreach (Kingdom o in w.getAttackers()) { if (o != null && o.getID() != k.getID() && w.isInWarWith(k, o) && seen.Add(o.getID())) res.Add(o); } } catch { }
                    try { foreach (Kingdom o in w.getDefenders()) { if (o != null && o.getID() != k.getID() && w.isInWarWith(k, o) && seen.Add(o.getID())) res.Add(o); } } catch { }
                }
            }
            catch { }
            return res;
        }

        private static bool IsAtWarWith(Kingdom k, long pEnemyId)
        {
            try
            {
                if (k == null || pEnemyId < 0) return false;
                Kingdom e = World.world.kingdoms.get(pEnemyId);
                if (e == null || e.isRekt() || !e.isAlive()) return false;
                return k.isInWarWith(e);
            }
            catch { return false; }
        }

        private static void PickTarget(Kingdom k, Army a, City cap, int pCount,
            out City pTarget, out long pEnemyId, out int pDefCount, out int pDist, out double pScore, out bool pHomeland)
        {
            pTarget = null; pEnemyId = -1L; pDefCount = 0; pDist = 0; pScore = double.MaxValue; pHomeland = false;
            try
            {
                WorldTile capTile = cap.getTile(false);
                if (capTile == null) return;
                List<Kingdom> enemies = EnemiesOf(k);
                for (int e = 0; e < enemies.Count; e++)
                {
                    Kingdom en = enemies[e];
                    if (en == null || en.data == null) continue;
                    List<City> cs = en.cities;
                    if (cs == null) continue;
                    for (int ci = 0; ci < cs.Count; ci++)
                    {
                        City c = cs[ci];
                        if (c == null || c.data == null) continue;
                        try { if (c.isRekt() || !c.isAlive()) continue; } catch { continue; }
                        try { if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue; } catch { }   // 只打正式城
                        WorldTile ct = null; try { ct = c.getTile(false); } catch { }
                        if (ct == null || !capTile.isSameIsland(ct)) continue;                                     // 同岛（不跨海）
                        double ddx = ct.posV3.x - capTile.posV3.x; double ddy = ct.posV3.y - capTile.posV3.y;
                        int dist = (int)Math.Ceiling(Math.Sqrt(ddx * ddx + ddy * ddy));
                        if (dist > CampaignMaxDist) continue;
                        int def = 0; try { def = c.countWarriors(); } catch { }
                        if (pCount < def + CampaignAdvantage) continue;                                            // 我 ≥ 守军+4
                        bool home = false;
                        try { home = c.data.last_kingdom_id == k.getID(); } catch { }
                        double score = def * CampaignDefWeight + dist * CampaignDistWeight - (home ? CampaignHomelandBonus : 0.0);
                        if (score < pScore - 0.0001)
                        {
                            pScore = score; pTarget = c; pEnemyId = en.getID(); pDefCount = def; pDist = dist; pHomeland = home;
                        }
                    }
                }
            }
            catch { }
        }

        /// <summary>每年跨年（Annual → Maintain 之后）：满足条件且未出征 → 发令出征。</summary>
        private static void TryStartCampaign(Kingdom k, Army a, int pYear)
        {
            try
            {
                if (k == null || k.data == null || a == null || a.data == null) return;
                if (a.isRekt() || !a.isAlive()) return;
                if (GetPhase(a) != PhaseIdle) return;
                int last = -1; try { k.data.get(KeyLastOrderYear, out last, -1); } catch { last = -1; }
                if (last >= 0 && pYear - last < CampaignIntervalYears) return;
                if (!AtWar(k)) return;
                City cap = null; try { cap = k.capital; } catch { }
                if (cap == null || cap.data == null || cap.isRekt() || !cap.isAlive()) return;
                if (cap.isInDanger() || cap.hasAttackZoneOrder()) return;     // 都城在战事/已有出征令 → 不另发令
                int count = CountAttached(a);
                int Q = GetQuotaOf(a);
                if (Q <= 0) { Q = ComputeQuota(k); try { a.data.set(AuxArmySystem.KeyAuxStrength, Q); } catch { } }
                int need = Math.Max(6, (int)Math.Ceiling(Q * CampaignNeedRatio));
                if (count < need) return;

                City target; long enemyId; int defCount; int dist; double score; bool homeland;
                PickTarget(k, a, cap, count, out target, out enemyId, out defCount, out dist, out score, out homeland);
                if (target == null || enemyId < 0) return;

                SetPhase(a, PhaseMarching);
                try
                {
                    a.data.set(KeyTargetCity, target.getID());
                    a.data.set(KeyTargetKingdom, enemyId);
                    a.data.set(KeyOrderYear, pYear);
                }
                catch { }
                try { k.data.set(KeyLastOrderYear, pYear); } catch { }
                try { int camps = 0; a.data.get(KeyCampaigns, out camps, 0); a.data.set(KeyCampaigns, camps + 1); } catch { }
                CampaignRuntime rt = Rt(a.getID());
                rt.path = null; rt.pathTarget = null; rt.lastTile = null; rt.stuck = 0f; rt.noFight = 0f;

                Kingdom enemy = null; try { enemy = World.world.kingdoms.get(enemyId); } catch { }
                string en = enemy != null ? (enemy.name ?? "?") : "?";
                string cn = target.name ?? "?";
                ExtLog.Info("CentralArmy: 出征 令 → 敌国 [" + en + "] 城 [" + cn + "]（距 " + dist + " 格，守军 " + defCount + "，我 " + count +
                            " 人" + (homeland ? "，收复故土" : "") + "；定额 " + Q + "）");
                try
                {
                    Chinese_Name.debug.LineageLedger.AddAnnalEventForKingdom(k, pYear,
                        "诏中央军「" + (a.name ?? "?") + "」出师，讨" + en + cn + "。");
                }
                catch { }
            }
            catch (Exception e) { ExtLog.Debug("CentralArmy.TryStartCampaign: " + e.Message); }
        }

        private static void CampaignTick()
        {
            try
            {
                List<Army> list = World.world.armies.list;
                if (list == null) return;
                int year = 0; try { year = Date.getCurrentYear(); } catch { }
                for (int i = 0; i < list.Count; i++)
                {
                    Army a = list[i];
                    if (a == null || a.data == null || a.isRekt() || !a.isAlive()) continue;
                    int phase = GetPhase(a);        // 绝大多数军队 phase=0 → 直接跳过（省 IsCentral 的多次数据读取）
                    if (phase == PhaseIdle) continue;
                    if (!IsCentral(a)) continue;
                    try { TickCampaignOne(a, phase, year); } catch { }
                }
            }
            catch { }
        }

        private static void BeginReturn(Army a, Kingdom k, int pYear, string pWhy)
        {
            SetPhase(a, PhaseReturning);
            CampaignRuntime rt = Rt(a.getID());
            rt.path = null; rt.pathTarget = null; rt.lastTile = null; rt.stuck = 0f; rt.noFight = 0f;
            string nm = a != null ? (a.name ?? "?") : "?";
            ExtLog.Info("CentralArmy: 中央军 [" + nm + "] 班师（" + pWhy + "）");
            try { Chinese_Name.debug.LineageLedger.AddAnnalEventForKingdom(k, pYear, "中央军「" + nm + "」班师（" + pWhy + "）。"); } catch { }
        }

        private static void TickCampaignOne(Army a, int phase, int pYear)
        {
            string nm = a.name ?? "?";
            Kingdom k = OwnerKingdom(a);
            if (k == null || k.data == null) return;
            City cap = null; try { cap = k.capital; } catch { }
            long tid = GetTargetCity(a);
            long tkid = GetTargetKingdom(a);
            City target = null; try { if (tid >= 0) target = World.world.cities.get(tid); } catch { }
            int count = CountAttached(a);
            int Q = GetQuotaOf(a);
            int orderYear = GetOrderYear(a);
            CampaignRuntime rt = Rt(a.getID());

            // ── 出征/接敌：共同撤退判定 ──
            if (phase == PhaseMarching || phase == PhaseEngaged)
            {
                if (count <= 0) { SetPhase(a, PhaseIdle); return; }   // 已无成员 → MaintainCentral 会撤销
                string why = null;
                int retreatLine = Math.Max(4, (int)Math.Ceiling(Q * CampaignRetreatRatio));
                if (count <= 3) why = "人 " + count + " ≤3";
                else if (count < retreatLine) why = "伤亡过重（人 " + count + " < " + retreatLine + "）";
                else if (orderYear >= 0 && pYear - orderYear >= CampaignMaxYears) why = "在外满 " + CampaignMaxYears + " 年";
                else if (cap == null || cap.data == null || cap.isRekt() || !cap.isAlive()) why = "都城已失";
                else if (cap.isInDanger() || cap.hasAttackZoneOrder()) why = "都城告急";
                else if (!IsAtWarWith(k, tkid)) why = "和议/停战";
                else if (target == null || target.data == null || target.isRekt() || !target.isAlive()) why = "目标城已不存在";
                else if (target.kingdom != null && target.kingdom.getID() == k.getID())
                {
                    // 已被我方占下 → 克城 → 班师
                    SetPhase(a, PhaseReturning);
                    rt.path = null; rt.noFight = 0f; rt.stuck = 0f; rt.lastTile = null;
                    ExtLog.Info("CentralArmy: 中央军 [" + nm + "] 克 [" + (target.name ?? "?") + "]！→ 班师");
                    try { Chinese_Name.debug.LineageLedger.AddAnnalEventForKingdom(k, pYear, "中央军克「" + (target.name ?? "?") + "」。"); } catch { }
                    return;
                }
                else if (target.kingdom != null && tkid >= 0 && target.kingdom.getID() != tkid) why = "目标城易主";
                if (why != null) { BeginReturn(a, k, pYear, why); return; }
            }

            // ── 出征：抵达/接敌 ──
            if (phase == PhaseMarching)
            {
                WorldTile tgt = null; try { tgt = target != null ? target.getTile(false) : null; } catch { }
                Actor leader = null; try { leader = a.getCaptain(); } catch { }
                bool near = false;
                if (tgt != null && leader != null && leader.current_tile != null && TileDist(leader.current_tile, tgt) <= CampaignReachDist) near = true;
                if (!near && target != null)
                {
                    try
                    {
                        List<Actor> all = World.world.units.getSimpleList();
                        for (int u = 0; u < all.Count; u++)
                        {
                            Actor x = all[u];
                            if (x == null || x.data == null || x.army != a) continue;
                            bool alive = false; try { alive = x.isAlive(); } catch { }
                            if (alive && x.city == target) { near = true; break; }
                        }
                    }
                    catch { }
                }
                if (!near) near = AnyInCombat(a);
                if (near)
                {
                    SetPhase(a, PhaseEngaged);
                    rt.noFight = 0f; rt.path = null; rt.stuck = 0f; rt.lastTile = null;
                    int def = 0; try { def = target != null ? target.countWarriors() : 0; } catch { }
                    ExtLog.Info("CentralArmy: 中央军 [" + nm + "] 抵近 [" + (target != null ? (target.name ?? "?") : "?") + "] → 接敌（守军 " + def + "，我 " + count + " 人）");
                }
                else if (UnityEngine.Time.realtimeSinceStartup - rt.logAt > 30f)
                {
                    rt.logAt = UnityEngine.Time.realtimeSinceStartup;
                    double dd = (tgt != null && leader != null && leader.current_tile != null) ? TileDist(leader.current_tile, tgt) : -1.0;
                    ExtLog.Info("CentralArmy: 中央军 [" + nm + "] 行军 → [" + (target != null ? (target.name ?? "?") : "?") + "]，尚距 " + (int)dd + " 格（我 " + count + " 人）");
                }
                return;
            }

            // ── 接敌：无战事计时 ──
            if (phase == PhaseEngaged)
            {
                bool fighting = AnyInCombat(a);
                if (fighting) rt.noFight = 0f;
                else rt.noFight += UnityEngine.Time.deltaTime;
                if (rt.noFight > CampaignNoFightSeconds)
                    BeginReturn(a, k, pYear, "接敌 " + (int)CampaignNoFightSeconds + " 秒无战事，城未下");
                return;
            }

            // ── 班师：回京 ──
            if (phase == PhaseReturning)
            {
                Actor leader = null; try { leader = a.getCaptain(); } catch { }
                WorldTile capTile = null; try { capTile = cap != null && cap.data != null && !cap.isRekt() ? cap.getTile(false) : null; } catch { }
                bool home = false;
                if (capTile != null && leader != null && leader.current_tile != null && TileDist(leader.current_tile, capTile) <= CampaignReachDist) home = true;
                if (!home && cap != null)
                {
                    try
                    {
                        List<Actor> all = World.world.units.getSimpleList();
                        for (int u = 0; u < all.Count; u++)
                        {
                            Actor x = all[u];
                            if (x == null || x.data == null || x.army != a) continue;
                            bool alive = false; try { alive = x.isAlive(); } catch { }
                            if (alive && x.city == cap) { home = true; break; }
                        }
                    }
                    catch { }
                }
                if (home)
                {
                    SetPhase(a, PhaseIdle);
                    rt.path = null; rt.pathTarget = null; rt.lastTile = null; rt.stuck = 0f; rt.noFight = 0f;
                    ExtLog.Info("CentralArmy: 中央军 [" + nm + "] 回京（驻 " + (cap != null ? (cap.name ?? "?") : "?") + "）");
                    return;
                }
                if (orderYear >= 0 && pYear - orderYear >= CampaignReturnMaxYears)
                {
                    SetPhase(a, PhaseIdle);
                    rt.path = null;
                    ExtLog.Info("CentralArmy: 中央军 [" + nm + "] 班师超时（" + CampaignReturnMaxYears + " 年未归）→ 就地驻止");
                }
                return;
            }
        }

        // ══════════════════════ 每 20 帧维护（国亡/都城失/无成员 → 撤销；校尉缺位 → 成员选；units 未刷 → 催） ══════════════════════

        private static void MaintainCentral()
        {
            try
            {
                _frame++;
                if ((_frame % 20) != 0) return;
                try { int rh = RehomeDangling(); if (rh > 0) ExtLog.Info("CentralArmy: 悬空王国巡检 → 回收 " + rh + " 人（改籍野人国）"); } catch { }
                List<Army> list = World.world.armies.list;
                if (list == null) return;
                var auxes = new List<Army>();
                for (int i = 0; i < list.Count; i++)
                {
                    Army a = list[i];
                    if (a == null || a.data == null || a.isRekt() || !a.isAlive()) continue;
                    if (IsCentral(a)) auxes.Add(a);
                }
                int year = 0; try { year = Date.getCurrentYear(); } catch { }
                for (int i = 0; i < auxes.Count; i++)
                {
                    Army a = auxes[i];
                    try
                    {
                        string nm = a.name ?? "?";
                        City c = null; try { c = a.getCity(); } catch { }
                        Kingdom k = OwnerKingdom(a);   // 2026-12-22：以都城所属国为准（校尉被掠走/改籍时不跟错国）
                        bool kBad = false;
                        try { kBad = k == null || k.data == null || k.isRekt() || !k.isAlive(); } catch { kBad = true; }
                        if (kBad)
                        {
                            Abolish(null, a, "国已不存", year, false);
                            continue;
                        }
                        int attached = CountAttached(a);
                        if (attached <= 0)
                        {
                            Abolish(k, a, "已无成员", year, true);
                            continue;
                        }
                        City cap = null; try { cap = k.capital; } catch { }
                        bool cBad = false;
                        try { cBad = c == null || c.data == null || c.isRekt() || !c.isAlive(); } catch { cBad = true; }
                        bool capOk = false;
                        try { capOk = cap != null && cap.data != null && !cap.isRekt() && cap.isAlive(); } catch { capOk = false; }
                        if (cBad)
                        {
                            if (capOk) AuxArmySystem.SetArmyCityField(a, cap);
                            else { Abolish(k, a, "都城已失", year, true); continue; }
                        }
                        else if (capOk && c != cap)
                        {
                            AuxArmySystem.SetArmyCityField(a, cap);   // 迁都 → 中央军跟着移驻新都
                        }
                        int cnt = 0; try { cnt = a.countUnits(); } catch { }
                        if (cnt <= 0) { try { World.world.armies.setDirtyUnits(a); } catch { } }
                        bool hasCap = false; try { hasCap = a.hasCaptain(); } catch { }
                        if (hasCap)
                        {
                            // 校尉被掠走/改籍（不再属本国）→ 视为缺位，从成员里重选
                            try
                            {
                                Actor ca = a.getCaptain();
                                if (ca == null || ca.data == null || ca.kingdom == null || ca.kingdom.getID() != k.getID())
                                {
                                    a.setCaptain(null);
                                    hasCap = false;
                                    ExtLog.Info("CentralArmy: 中央军 [" + nm + "] 校尉已不属本国 → 缺位，另选");
                                }
                            }
                            catch { }
                        }
                        if (!hasCap)
                        {
                            Actor p = PickFromMembers(a);
                            if (p != null)
                            {
                                try { a.setCaptain(p, false); UpdateOfficer(k, p); } catch { }
                                try { Ext1Chronicle.RecordDeed(p.getID(), p.name ?? "?", k, null, "office", "继任中央军「" + nm + "」校尉"); } catch { }
                                ExtLog.Info("CentralArmy: 中央军 [" + nm + "] 校尉缺位 → " + (p.name ?? "?") + " 继任");
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
    }
}
