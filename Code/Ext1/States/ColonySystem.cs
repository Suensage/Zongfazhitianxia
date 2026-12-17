using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 需求21：商业国家的殖民地体系（2026-12-15 用户定）。
    ///
    /// ═══ 规则 ═══
    ///
    ///   · 商业国（首都是商业城、上限 1 城）占领超限 → 新占领城变成**殖民地**：
    ///       新国家类型「殖民地」+ 新城市类型「殖民地」
    ///       按当地地形分：农耕殖民地 / 游牧殖民地（`ext1_colony_nature`）
    ///       国号「X殖民地」（独立后恢复「X国」）
    ///   · 与宗主国：同盟（盟友关系一致）、Opinion 盟友
    ///   · 殖民地**不计入宗主国城市数**（是独立国家）；自身**最多 1 城**
    ///   · 殖民地**不能主动宣战**（也不能主动劫掠）
    ///   · 纳贡：每年 金库 20% + 粮食 5% → 宗主国首都（金库保留 ≥ 30 gold）
    ///   · 人口迁移：宗主国 超人口上限 → 迁走总人口 20%；有无家可归者 → 迁走无家可归者
    ///       目标 = 人口未满的殖民地（按余量分摊）
    ///   · 军队：商业国 = 农耕 3 倍；殖民地 = 农耕 0.5 倍（NomadWarriorPatch）
    ///       殖民地每年新招军人 → 20% 迁入宗主国成为宗主国军队
    ///   · 殖民期限 25 年；**每 25 年续约一次**（2026-12-15 用户定）：续约金 = 本期限纳贡金×50%×离心加价；
    ///     续约金 > 宗主国国库 1/5 → 放弃殖民地；离心≥12 / 殖民地付不起 → 独立；否则付钱续 25 年
    ///     （旧「事件加速独立」改为离心分：续约加价 + 过高拒续）
    ///   · 独立（解盟 + 好感 +10 友好；性质 → 农耕/游牧；宗主国首都被攻陷 / 宗主国已亡 → 立即独立）
    ///
    /// ═══ 挂点 ═══
    ///
    ///   City.finishCapture prefix/postfix → 宗主国首都被攻陷 → 其殖民地立即独立
    ///   DiplomacyManager.startWar prefix    → 殖民地不能主动宣战
    ///   （其余为年度 Tick：GeoRegionMapPainter 每帧驱动）
    /// ═══
    /// </summary>
    internal static class ColonySystem
    {
        public static bool Enabled = true;

        // ── 参数 ──
        /// <summary>殖民期限（年）：每 25 年一次「续约」结算（2026-12-15 用户定，取代旧「25 年自动独立」）。</summary>
        public const int COLONY_YEARS = 25;
        // ── 25 年续约（2026-12-15 用户定）──
        /// <summary>续约金 = 本期限从殖民地收到的纳贡金累计 × 此比例（一半）。</summary>
        public const float RENEW_FEE_RATIO = 0.5f;
        /// <summary>续约金 > 宗主国国库 × 此比例 → 宗主国放弃该殖民地（独立）。用户定：1/5。</summary>
        public const float RENEW_TREASURY_LIMIT_RATIO = 0.20f;
        /// <summary>离心分加价：每 1 分离心 → 续约金 +5%。</summary>
        public const float RENEW_UNREST_STEP = 0.05f;
        /// <summary>离心加价最多 +50%（离心分封顶 10）。</summary>
        public const int RENEW_UNREST_MAX = 10;
        /// <summary>本期限离心分 ≥ 此值 → 殖民地拒绝续约 → 独立（旧的加速事件改作此用）。</summary>
        public const int RENEW_UNREST_REFUSE = 12;
        /// <summary>宗主国超上限 → 迁走总人口的 20%。</summary>
        public const float MIGRATE_POP_RATIO = 0.20f;
        /// <summary>殖民地新招军人的 20% 迁入宗主国。</summary>
        public const float ARMY_TRANSFER_RATIO = 0.20f;
        /// <summary>纳贡：金库 gold 的 20%。</summary>
        public const float TRIBUTE_GOLD_RATIO = 0.20f;
        /// <summary>纳贡：粮食的 5%。</summary>
        public const float TRIBUTE_FOOD_RATIO = 0.05f;
        /// <summary>纳贡后殖民地金库保留的底线。</summary>
        public const int TRIBUTE_KEEP_GOLD = 30;
        /// <summary>续约时殖民地金库保留额（2026-12-16：30→10；实测殖民地金库仅 6–11，30 导致到期必独立）。</summary>
        public const int RENEW_KEEP_GOLD = 10;

        // ── 存档键（国家/城市 data）──
        public const string KeySuzerain = "ext1_colony_suzerain";
        public const string KeySince = "ext1_colony_since_year";
        public const string KeyProgress = "ext1_colony_progress";   // 旧字段（已不用，写作 0；进度改为按年数算）
        public const string KeyTermTax = "ext1_colony_term_tax";    // 本期限累计纳贡金（续约金 = 它的一半）
        public const string KeyTermUnrest = "ext1_colony_term_unrest"; // 本期限离心分（旧加速事件累计）
        public const string KeyNature = "ext1_colony_nature";
        public const string KeyLastWarriors = "ext1_colony_last_warriors";
        public const string KeyTribute = "ext1_colony_tribute";
        public const string KeyKingId = "ext1_colony_suzerain_king";
        public const string KeyNoKingYears = "ext1_colony_noking_years";

        // ── 统计 ──
        public static int ColoniesFounded, ConquestColonies, TributeGold, TributeFood;
        public static int Migrated, ArmySent, Independences, Events, BlockedWars;
        public static int Renewals, Abandoned;

        private static bool _patched;
        private static int _year = int.MinValue;
        private static int _worldSeed = int.MinValue;

        // finishCapture prefix → postfix 传递（同步调用，主线程）
        private static City _capCity;
        private static Kingdom _capOldOwner;

        // ── 捕获队列（City.setKingdom 钩子兜底）──
        // ★ 为什么需要：finishCapture 的 postfix 一直没生效（诊断中），年度兜底又在「同一帧城区列表还是脏的」
        //   情况下不稳定；改为在 setKingdom 时把「易主到商业国/殖民地」的城记下来，下一帧统一处理成殖民地。
        private static readonly List<City> _pendingCaptures = new List<City>();
        /// <summary>2026-12-18：最近一次 CreateColony 失败的城（找不到合资格君主 / makeOwnKingdom 返回 null）→ 本轮不重试，避免反复拆城与刷屏。</summary>
        private static long _lastFailCityId = -1L;
        private static readonly Dictionary<City, int> _pendingTries = new Dictionary<City, int>();
        /// <summary>2026-12-18：和谈割城的一次性抑制 —— `joinAnotherKingdom` 走 setKingdom 时不要把「割来的城」当战利品再变成殖民地。</summary>
        public static bool SuppressNextCapture;
        private static Kingdom _skOld;
        private static int _diagTickLogged = int.MinValue;

        public static void Reset()
        {
            _year = int.MinValue;
            _worldSeed = int.MinValue;
            _capCity = null;
            _capOldOwner = null;
            _pendingCaptures.Clear();
            _pendingTries.Clear();
            _skOld = null;
            _diagTickLogged = int.MinValue;
            ColoniesFounded = ConquestColonies = TributeGold = TributeFood = 0;
            Migrated = ArmySent = Independences = Events = BlockedWars = 0;
            Renewals = Abandoned = 0;
        }

        public static string Stat()
        {
            return $"殖民地 {ColoniesFounded} 个（占领 {ConquestColonies}），纳贡 {TributeGold} gold+{TributeFood} 粮，" +
                   $"迁入殖民地 {Migrated} 人，军输 {ArmySent} 人，续约 {Renewals} 次，放弃 {Abandoned} 个，独立 {Independences} 次，离心事件 {Events}，拦宣战 {BlockedWars}";
        }

        // ═══════════ 安装 ═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;

            // ① 首都被攻陷 → 其殖民地立即独立
            try
            {
                MethodInfo m = typeof(City).GetMethod("finishCapture",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m,
                        prefix: new HarmonyMethod(typeof(ColonySystem), nameof(CapturePrefix)),
                        postfix: new HarmonyMethod(typeof(ColonySystem), nameof(CapturePostfix)));
                    ExtLog.Info("Colony: 已挂 City.finishCapture（宗主国首都被攻陷 → 殖民地立即独立）");
                }
                else ExtLog.Warn("Colony: 未找到 finishCapture");
            }
            catch (Exception e) { ExtLog.Warn("Colony: finishCapture 挂载失败 " + e.Message); }

            // ①-b 捕获队列：City.setKingdom 钩子（易主到商业国/殖民地 → 记下来下一帧建殖民地）
            try
            {
                MethodInfo m = typeof(City).GetMethod("setKingdom",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m,
                        prefix: new HarmonyMethod(typeof(ColonySystem), nameof(SetKingdomPrefix)),
                        postfix: new HarmonyMethod(typeof(ColonySystem), nameof(SetKingdomPostfix)));
                    ExtLog.Info("Colony: 已挂 City.setKingdom（捕获队列 → 殖民地）");
                }
                else ExtLog.Warn("Colony: 未找到 setKingdom");
            }
            catch (Exception e) { ExtLog.Warn("Colony: setKingdom 挂载失败 " + e.Message); }

            // ② 殖民地不能主动宣战
            try
            {
                MethodInfo m = typeof(DiplomacyManager).GetMethod("startWar",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(ColonySystem), nameof(StartWarPrefix)));
                    ExtLog.Info("Colony: 已挂 DiplomacyManager.startWar（殖民地不能主动宣战）");
                }
                else ExtLog.Warn("Colony: 未找到 startWar");
            }
            catch (Exception e) { ExtLog.Warn("Colony: startWar 挂载失败 " + e.Message); }

            _patched = true;
        }

        // ═══════════ 挂点：finishCapture ═══════════

        private static void CapturePrefix(City __instance)
        {
            try
            {
                _capCity = __instance;
                _capOldOwner = __instance != null ? __instance.kingdom : null;
            }
            catch
            {
                _capCity = null;
                _capOldOwner = null;
            }
        }

        private static void CapturePostfix(City __instance)
        {
            try
            {
                if (_capCity != __instance) return;

                City cap = _capCity;
                Kingdom oldOwner = _capOldOwner;
                _capCity = null;
                _capOldOwner = null;
                if (cap == null || oldOwner == null) return;

                // 旧主的首都被攻陷（或旧主已经无城）→ 其所有殖民地立即独立
                bool wasCapital = false;
                try { wasCapital = oldOwner.capital == cap; } catch { }
                if (!wasCapital)
                {
                    try { wasCapital = oldOwner.cities == null || oldOwner.cities.Count == 0; } catch { }
                }
                if (!wasCapital) return;

                List<Kingdom> colonies = FindColonies(oldOwner);
                for (int i = 0; i < colonies.Count; i++)
                {
                    DoIndependence(colonies[i], "宗主国首都被攻陷");
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Colony.CapturePostfix: " + e.Message);
            }
        }

        // ═══════════ 挂点：startWar ═══════════

        private static bool StartWarPrefix(Kingdom __0, Kingdom __1, object __2)
        {
            if (!Enabled) return true;
            try
            {
                if (__0 == null) return true;
                if (StateKindSystem.GetKind(__0) != StateKind.Colony) return true;
                if (!StateKindSystem.IsColonyKingdom(__0)) return true;

                BlockedWars++;
                string target = "?";
                try { if (__1 != null) target = __1.name; } catch { }
                ExtLog.Info($"Colony: [{__0.name}] 是殖民地，不能主动宣战（对 [{target}]）");
                return false;
            }
            catch { return true; }
        }

        // ═══════════ 捕获队列（City.setKingdom 钩子 → 下一帧建殖民地）═══════════

        private static void SetKingdomPrefix(City __instance)
        {
            try { _skOld = __instance != null ? __instance.kingdom : null; }
            catch { _skOld = null; }
        }

        private static bool StoredKindIsCommercialOrColony(Kingdom pKingdom)
        {
            if (pKingdom == null || pKingdom.data == null) return false;
            try
            {
                string raw = string.Empty;
                pKingdom.data.get(StateKindSystem.KeyKind, out raw, string.Empty);
                StateKind kind;
                if (!StateKindSystem.TryParse(raw, out kind)) return false;
                return kind == StateKind.Commercial || kind == StateKind.Colony;
            }
            catch { return false; }
        }

        private static void SetKingdomPostfix(City __instance)
        {
            try
            {
                Kingdom oldK = _skOld;
                _skOld = null;
                if (SuppressNextCapture) { SuppressNextCapture = false; return; }   // 2026-12-18：和谈割城 → 不进捕获队列
                if (__instance == null || __instance.data == null) return;
                if (oldK == null) return;                       // 新城市 / 读档：不算「易主」

                Kingdom newK = null;
                try { newK = __instance.kingdom; } catch { }
                if (newK == null || newK == oldK) return;
                if (!StoredKindIsCommercialOrColony(newK)) return;
                if (!_pendingCaptures.Contains(__instance)) _pendingCaptures.Add(__instance);
            }
            catch { }
        }

        /// <summary>每帧调用（GeoRegionMapPainter.Tick 最前面）：处理捕获队列 → 建殖民地。</summary>
        public static void FrameTick()
        {
            if (!Enabled || _pendingCaptures.Count == 0) return;

            try
            {
                if (World.world == null || World.world.kingdoms == null)
                {
                    _pendingCaptures.Clear();
                    return;
                }

                List<City> list = new List<City>(_pendingCaptures);
                _pendingCaptures.Clear();

                for (int i = 0; i < list.Count; i++)
                {
                    City c = list[i];
                    try
                    {
                        if (c == null || c.data == null || c.isRekt() || !c.isAlive()) continue;
                        Kingdom owner = null;
                        try { owner = c.kingdom; } catch { }
                        if (owner == null) continue;
                        try { if (owner.isRekt() || !owner.isAlive()) continue; } catch { continue; }

                        StateKind ownerKind = StateKindSystem.GetKind(owner);
                        Kingdom suz = null;

                        if (ownerKind == StateKind.Commercial)
                        {
                            City cap = CapitalOf(owner);
                            if (cap == null || cap == c) continue;                        // 首都本身不算
                            if (StateKindSystem.GetCityKind(cap) != StateKind.Commercial) continue;
                            suz = owner;
                        }
                        else if (ownerKind == StateKind.Colony)
                        {
                            suz = StateKindSystem.GetSuzerain(owner);
                            if (suz == null) continue;
                            City colonyCap = CapitalOf(owner);
                            if (colonyCap == null || colonyCap == c) continue;            // 殖民地自己的首都不算
                        }
                        else continue;

                        City home = CapitalOf(suz);
                        if (home == null || home == c) continue;

                        int tries = 0;
                        try { _pendingTries.TryGetValue(c, out tries); } catch { }
                        tries++;

                        ExtLog.Info($"Colony: 捕获队列 → [{c.name}] 易主到 [{owner.name}]（{StateKindSystem.Label(ownerKind)}）→ 建殖民地（宗主国 [{suz.name}]，第 {tries} 次尝试）");
                        Kingdom made = CreateColony(suz, c, home, true);
                        if (made == null)
                        {
                            // 建殖民地失败（可能是帧内的管理器中锁定/时机问题）→ 下一帧重试
                            if (tries < 30 && c.kingdom == owner && _lastFailCityId != c.getID())
                            {
                                _pendingTries[c] = tries;
                                if (!_pendingCaptures.Contains(c)) _pendingCaptures.Add(c);
                            }
                            else
                            {
                                try { _pendingTries.Remove(c); } catch { }
                                ExtLog.Info($"Colony: [{c.name}] 捕获队列建殖民地连续失败 {tries} 次，放弃（年度兜底会再试）");
                            }
                        }
                        else
                        {
                            try { _pendingTries.Remove(c); } catch { }
                        }
                    }
                    catch (Exception e) { ExtLog.Debug("Colony.FrameTick: " + e.Message); }
                }
            }
            catch (Exception e) { ExtLog.Debug("Colony.FrameTick: " + e.Message); }
        }

        // ═══════════ 建立殖民地 ═══════════

        /// <summary>
        /// 把 pCity 变成 pSuzerain 的殖民地（原「占领超限 → 建国 + 结盟」改成殖民地）。
        /// 返回新殖民地国家；失败返回 null。
        /// </summary>
        public static Kingdom CreateColony(Kingdom pSuzerain, City pCity, City pHome, bool pFromConquest)
        {
            if (pSuzerain == null || pCity == null || pCity.data == null) return null;
            Kingdom owner = null;
            try { owner = pCity.kingdom; } catch { }
            // 说明：待拆的城本来就属于宗主国（owner == pSuzerain）—— 占领/拆邦都是「从宗主国拆出来」，
            // 所以这里不能要求 owner != pSuzerain（2026-12-15 修：之前误加了这个守卫，导致殖民地永远建不出来）
            if (owner == null) return null;

            string stage = "入口";
            _lastFailCityId = -1L;
            try
            {
                ExtLog.Info($"ColonyDiag: CreateColony 开始 —— 宗主国 [{pSuzerain.name}]，城 [{pCity.name}]（现属 [{owner.name}]），保留城 [{(pHome != null ? pHome.name : "null")}]");

                // ① 先找「有开国资格」的君主（2026-12-18 修：与 KingdomFoundingPatch 同口径；找不到就不动城、不迁资源）
                //    旧流程先迁资源再 makeOwnKingdom；若君主被开国门禁拦下（女性/非成年等），原版 makeOwnKingdom 已先把城
                //    移出王国并撤掉城主 → 城被拆空成无主、且每帧重试、每年重试 → 223 年 NRE 风暴的根源。
                stage = "找君主";
                Actor founder = PickFounder(pCity);
                if (founder == null)
                {
                    _lastFailCityId = pCity.getID();
                    ExtLog.Warn($"Colony: [{pCity.name}] 找不到有开国资格的君主（成年男性等），跳过建殖民地（本轮不重试）");
                    return null;
                }

                // ② 迁走 X% 资源：X = min(保留城军队人数, 50) → 搬到宗主国保留城
                stage = "迁资源";
                int army = 0;
                if (pHome != null) { try { army = pHome.status != null ? pHome.status.warriors_current : 0; } catch { } }
                if (army < 0) army = 0;
                int x = Math.Min(army, CommercialStateSystem.MAX_MIGRATE_PERCENT);
                int moved = 0;
                if (x > 0 && pHome != null) moved = CommercialStateSystem.MovePercentResources(pCity, pHome, x);
                ExtLog.Info($"ColonyDiag: 阶段[迁资源] 完成（x={x}，moved={moved}）→ makeOwnKingdom");

                // ③ 新国家（原版「城市独立建国」）
                Kingdom nk = null;
                stage = "makeOwnKingdom";
                ExtLog.Info($"ColonyDiag: 阶段[找君主] 完成 founder=[{founder.name}]（leader={(pCity.leader != null ? pCity.leader.name : "null")}）→ makeOwnKingdom");
                try { nk = pCity.makeOwnKingdom(founder, false, false); }
                catch (Exception e) { ExtLog.Warn($"Colony: makeOwnKingdom 异常 [{e.GetType().Name}] {e.Message}"); }
                if (nk == null)
                {
                    _lastFailCityId = pCity.getID();
                    ExtLog.Warn($"Colony: makeOwnKingdom 返回 null（城 [{pCity.name}]，founder=[{founder.name}]）→ 本轮不重试");
                    return null;
                }
                ExtLog.Info($"ColonyDiag: 阶段[makeOwnKingdom] 完成 → 新国 [{nk.name}]（id={nk.getID()}）");

                try { founder.joinCity(pCity); } catch { }
                try { nk.setCapital(pCity); } catch { }

                // ③ 国号底名 = 城市名 + 国（SyncName(Colony) 会变成「X殖民地」）
                stage = "国号/地形";
                string cityName = "";
                try { cityName = pCity.name; } catch { }
                if (string.IsNullOrEmpty(cityName)) cityName = "新";
                try { nk.setName(cityName + "国", true); } catch { }

                // ④ 当地情况 → 农耕 / 游牧殖民地
                float ratio;
                StateKind terrain = StateKindSystem.TerrainKindOf(pCity, out ratio);
                bool nomadic = terrain == StateKind.Nomadic;
                string nature = nomadic ? StateKindSystem.ValueNomadic : StateKindSystem.ValueAgrarian;

                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }

                long sid = 0L;
                try { sid = pSuzerain.getID(); } catch { }
                int warriors = 0;
                try { warriors = pCity.status != null ? pCity.status.warriors_current : 0; } catch { }
                long kingId = 0L;
                try { if (pSuzerain.king != null) kingId = pSuzerain.king.getID(); } catch { }

                // ⑤ 写殖民地数据（城市 + 国家）
                stage = "写数据";
                try
                {
                    nk.data.set(KeySuzerain, sid);
                    nk.data.set(KeySince, year);
                    nk.data.set(KeyProgress, 0);
                    nk.data.set(KeyTermTax, 0);
                    nk.data.set(KeyTermUnrest, 0);
                    nk.data.set(KeyNature, nature);
                    nk.data.set(KeyLastWarriors, warriors);
                    nk.data.set(KeyTribute, 0);
                    nk.data.set(KeyKingId, kingId);
                    nk.data.set(KeyNoKingYears, 0);
                }
                catch { }
                try
                {
                    pCity.data.set(KeySuzerain, sid);
                    pCity.data.set(KeyNature, nature);
                    pCity.data.set(KeySince, year);
                }
                catch { }

                // ⑥ 强制 城市性质=殖民地、国家性质=殖民地（国号「X殖民地」）
                stage = "ForceKind";
                StateKindSystem.ForceCityKind(pCity, StateKind.Colony);
                StateKindSystem.ForceKingdomKind(nk, StateKind.Colony);
                ExtLog.Info($"ColonyDiag: 阶段[ForceKind] 完成 → [{nk.name}]");

                // ⑦ 与宗主国结盟（与现有盟友关系一致；Opinion 走结盟 +20）
                //   注意：forceAlliance 返回 true 仅表示「新建了同盟」；宗主国已有同盟时新殖民地是加入现有同盟，
                //   返回值是 false —— 所以这里用「两者是否在同一同盟」判断结盟成功（2026-12-15 修文案误导）。
                stage = "结盟";
                bool allied = false;
                try
                {
                    if (World.world.alliances != null)
                    {
                        World.world.alliances.forceAlliance(pSuzerain, nk);
                        Alliance al = pSuzerain.getAlliance();
                        allied = al != null && al.hasKingdom(nk);
                    }
                }
                catch (Exception e) { ExtLog.Warn("Colony.forceAlliance 异常: " + e.Message); }

                // ⑧ 游牧殖民地 → 初始牲畜（3 对）
                if (nomadic) { try { LivestockSystem.EnsureInitialHerd(nk); } catch { } }

                ColoniesFounded++;
                if (pFromConquest) ConquestColonies++;

                // 史官：置殖民地（本纪 on 宗主国 + 全史/简报）
                try
                {
                    string founderName = "";
                    long founderId = -1L;
                    try { if (nk.king != null) { founderName = nk.king.name; if (nk.king.data != null) founderId = nk.king.getID(); } } catch { }
                    ZongFaZhiExt.Chronicle.Ext1Chronicle.ColonyFounded(pSuzerain, nk, pCity, pFromConquest, founderName, founderId);
                }
                catch { }

                string suzName = pSuzerain.name;
                string colName = nk.name;
                ExtLog.Info($"Colony: [{suzName}] 建殖民地 [{colName}]（城 [{cityName}]）" +
                            $"（{(nomadic ? "游牧" : "农耕")}殖民地；与宗主国{(allied ? "已结盟" : "结盟失败")}；" +
                            $"迁走资源 {moved}（{x}%）；殖民期 {COLONY_YEARS} 年）");
                return nk;
            }
            catch (Exception e)
            {
                ExtLog.Warn($"Colony.CreateColony 异常（阶段 {stage}）：[{e.GetType().Name}] {e.Message}");
                return null;
            }
        }

        /// <summary>开国资格（宗法制门禁口径：成年男性等；见 KingdomFoundingPatch / PatriarchalSystem.CanFoundKingdom）。</summary>
        private static bool CanFound(Actor pActor)
        {
            try
            {
                if (pActor == null || pActor.data == null) return false;
                return Chinese_Name.lineage.PatriarchalSystem.CanFoundKingdom(pActor);
            }
            catch { return true; }   // 拿不到口径时不挡（退回旧行为）
        }

        /// <summary>2026-12-18：只挑「有开国资格」的君主（原版 makeOwnKingdom 会先把城移出王国并撤城主，
        /// 若被开国门禁拦下，城会变成无主空壳 → 所以必须先确认君主够格）。</summary>
        private static Actor PickFounder(City pCity)
        {
            Actor founder = null;
            try { founder = pCity.leader; } catch { }
            if (founder != null && founder.isAlive() && CanFound(founder)) return founder;

            try
            {
                foreach (Actor a in pCity.getUnits())
                {
                    if (a == null) continue;
                    try { if (a.asset != null && a.asset.is_boat) continue; } catch { }
                    if (!a.isAlive()) continue;
                    if (!CanFound(a)) continue;
                    founder = a;
                    break;
                }
            }
            catch { }
            return founder;
        }

        // ═══════════ 年度 Tick（GeoRegionMapPainter 每帧驱动）═══════════

        public static void Tick()
        {
            if (!Enabled) return;

            try
            {
                if (World.world == null || World.world.kingdoms == null) return;

                int seed = 0;
                try { seed = MapBox.current_world_seed_id; } catch { }
                if (seed != _worldSeed)
                {
                    _worldSeed = seed;
                    _year = int.MinValue;
                }

                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (year == _year) return;
                _year = year;
                if (year <= 0) return;

                List<Kingdom> ks = World.world.kingdoms.list;
                if (ks == null) return;

                // 索引：id → kingdom；殖民地列表
                var byId = new Dictionary<long, Kingdom>();
                var bySuzerain = new Dictionary<long, List<Kingdom>>();
                var colonies = new List<Kingdom>();

                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom k = ks[i];
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }

                    long id = 0L;
                    try { id = k.getID(); } catch { }
                    if (id != 0L) byId[id] = k;

                    long sid = 0L;
                    try { k.data.get(KeySuzerain, out sid, 0L); } catch { }
                    if (sid <= 0L) continue;

                    colonies.Add(k);
                    List<Kingdom> lst;
                    if (!bySuzerain.TryGetValue(sid, out lst))
                    {
                        lst = new List<Kingdom>();
                        bySuzerain[sid] = lst;
                    }
                    lst.Add(k);
                }

                if (colonies.Count == 0) return;

                // ① 各殖民地年度结算
                for (int i = 0; i < colonies.Count; i++)
                {
                    Kingdom col = colonies[i];
                    long sid = 0L;
                    try { col.data.get(KeySuzerain, out sid, 0L); } catch { }

                    Kingdom suz = null;
                    byId.TryGetValue(sid, out suz);

                    bool suzGone = false;
                    try
                    {
                        suzGone = suz == null || suz.isRekt() || !suz.isAlive()
                                  || suz.cities == null || suz.cities.Count == 0;
                    }
                    catch { suzGone = true; }

                    if (suzGone)
                    {
                        DoIndependence(col, "宗主国已亡");
                        continue;
                    }

                    try { ProcessColonyYear(col, suz, year); }
                    catch (Exception e) { ExtLog.Debug("Colony.ProcessColonyYear: " + e.Message); }
                }

                // ② 宗主国侧：超限人口 / 无家可归者 → 迁入人口未满的殖民地
                foreach (KeyValuePair<long, List<Kingdom>> kv in bySuzerain)
                {
                    Kingdom suz = null;
                    byId.TryGetValue(kv.Key, out suz);
                    if (suz == null) continue;
                    try { if (suz.isRekt() || !suz.isAlive() || suz.cities == null || suz.cities.Count == 0) continue; } catch { continue; }

                    List<Kingdom> alive = new List<Kingdom>();
                    for (int i = 0; i < kv.Value.Count; i++)
                    {
                        Kingdom c = kv.Value[i];
                        try
                        {
                            if (c == null || c.isRekt() || !c.isAlive()) continue;
                            long ss = 0L;
                            try { c.data.get(KeySuzerain, out ss, 0L); } catch { }
                            if (ss == kv.Key) alive.Add(c);
                        }
                        catch { }
                    }
                    if (alive.Count == 0) continue;

                    try { MigrateFromSuzerain(suz, alive); }
                    catch (Exception e) { ExtLog.Debug("Colony.MigrateFromSuzerain: " + e.Message); }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Colony.Tick: " + e.Message);
            }
        }

        // ═══════════ 单个殖民地：纳贡 / 军输 / 进度 / 独立 ═══════════

        private static void ProcessColonyYear(Kingdom pColony, Kingdom pSuzerain, int pYear)
        {
            City colCity = CapitalOf(pColony);
            City suzHome = CapitalOf(pSuzerain);
            if (colCity == null || suzHome == null) return;

            // 殖民地最多 1 城：年度兜底（非占领途径多出来的城 → 转成宗主国的新殖民地）
            try
            {
                List<City> colCities = pColony.cities;
                if (colCities != null)
                {
                    // 据点不计入城市数：只数「非据点」城
                    int realCount = 0;
                    for (int i = 0; i < colCities.Count; i++)
                    {
                        City c = colCities[i];
                        if (c == null || c.data == null) continue;
                        try { if (c.isRekt() || !c.isAlive() || c.kingdom != pColony) continue; } catch { continue; }
                        if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue;
                        realCount++;
                    }
                    if (realCount > 1)
                    {
                        var extras = new List<City>();
                        for (int i = 0; i < colCities.Count; i++)
                        {
                            City c = colCities[i];
                            if (c == null || c == colCity || c.data == null) continue;
                            try { if (c.kingdom != pColony || c.isRekt() || !c.isAlive()) continue; } catch { continue; }
                            if (StateKindSystem.GetCityKind(c) == StateKind.Stronghold) continue;
                            extras.Add(c);
                        }
                        for (int i = 0; i < extras.Count; i++)
                        {
                            CreateColony(pSuzerain, extras[i], suzHome, false);
                        }
                    }
                }
            }
            catch { }

            // 建国当年不结算（下一年开始算第 1 年）
            int since = 0;
            try { pColony.data.get(KeySince, out since, 0); } catch { }
            if (since >= pYear)
            {
                try { pColony.data.set(KeyLastWarriors, colCity.status != null ? colCity.status.warriors_current : 0); } catch { }
                return;
            }

            // ① 纳贡：金库 20% + 粮食 5%
            int gold = PayGoldTribute(pColony, colCity, pSuzerain, suzHome);
            int food = PayFoodTribute(colCity, suzHome, pColony);
            TributeGold += gold;
            TributeFood += food;

            // ② 军队输送：新招军人的 20% → 宗主国首都
            TransferNewWarriors(pColony, colCity, suzHome);

            // ③ 离心事件 → 本期限离心分（2026-12-15：旧「加速独立」改作续约加价 / 过高拒续）
            string detail;
            int add = ComputeUnrest(pColony, pSuzerain, colCity, suzHome, out detail);

            int unrest = 0;
            try { pColony.data.get(KeyTermUnrest, out unrest, 0); } catch { }
            unrest += add;
            try { pColony.data.set(KeyTermUnrest, unrest); } catch { }

            int termTax = 0;
            try { pColony.data.get(KeyTermTax, out termTax, 0); } catch { }

            int passed = pYear - since;

            // ④ 每 25 年：续约结算（付钱续 25 年 / 放弃殖民地）
            if (unrest >= RENEW_UNREST_REFUSE && unrest - add < RENEW_UNREST_REFUSE)
            {
                try { ZongFaZhiExt.Chronicle.Ext1Chronicle.ColonyUnrest(pColony, unrest); } catch { }
            }

            if (passed >= COLONY_YEARS)
            {
                RenewalSettlement(pColony, pSuzerain, colCity, suzHome, since, pYear, termTax, unrest);
                return;
            }

            // ⑤ 游牧殖民地：初始牲畜兜底（首都就绪后补发）
            if (StateKindSystem.ColonyNature(pColony) == StateKind.Nomadic)
            {
                try { LivestockSystem.EnsureInitialHerd(pColony); } catch { }
            }

            string unrestTxt = add > 0 ? $"本年离心 +{add}：{detail}" : "本年无离心事件";
            ExtLog.Info($"Colony: [{pColony.name}] 殖民期限 {passed}/{COLONY_YEARS} 年（本期限纳贡 {termTax}，离心 {unrest}；{unrestTxt}）" +
                        $"；宗主国 [{pSuzerain.name}]（距续约 {COLONY_YEARS - passed} 年）");
        }

        // ═══════════ 25 年续约结算（2026-12-15 用户定）═══════════

        /// <summary>
        /// 殖民地每 25 年一次结算（取代旧「25 年自动独立」）：
        ///   续约金 = 本期限从该殖民地收到的纳贡金 × 50% ×（1 + 离心分×5%，离心分封顶 10）
        ///   · 续约金 &gt; 宗主国国库（各城金库之和）× 1/5 → 宗主国**放弃该殖民地**（独立）；
        ///   · 离心分 ≥ 12 → 殖民地**拒绝续约** → 独立；
        ///   · 殖民地金库不够付 / 支付失败 → 放弃（独立）；
        ///   · 否则：殖民地支付续约金给宗主国 → 进入新的 25 年期限（累计清零）。
        /// </summary>
        private static void RenewalSettlement(Kingdom pColony, Kingdom pSuzerain, City pColCity, City pSuzHome,
                                              int pSince, int pYear, int pTermTax, int pUnrest)
        {
            try
            {
                // 旧档兜底：没有分期限累计时，用全局纳贡累计（KeyTribute）近似本期限税收
                if (pTermTax <= 0)
                {
                    try { pColony.data.get(KeyTribute, out pTermTax, 0); } catch { }
                }

                int suzWealth = TotalGold(pSuzerain);
                int limit = (int)(suzWealth * RENEW_TREASURY_LIMIT_RATIO);
                float mult = 1f + Math.Min(pUnrest, RENEW_UNREST_MAX) * RENEW_UNREST_STEP;
                int fee = (int)Math.Round(pTermTax * RENEW_FEE_RATIO * mult);
                if (fee < 1) fee = 1;

                ExtLog.Info($"Colony: [{pColony.name}] 25 年期限届满（{pSince}–{pYear} 年）→ 续约金 {fee}（本期限纳贡 {pTermTax}×50%×{mult:0.00}；离心 {pUnrest}）；宗主国 [{pSuzerain.name}] 国库 {suzWealth} 的 1/5 = {limit}");

                string reason = null;

                if (fee > limit)
                {
                    reason = $"续约金 {fee} 超过宗主国国库 {suzWealth} 的 1/5（{limit}）";
                }
                else if (pUnrest >= RENEW_UNREST_REFUSE)
                {
                    reason = $"殖民地离心 {pUnrest} ≥ {RENEW_UNREST_REFUSE}，拒绝续约";
                }
                else
                {
                    int avail = 0;
                    try { avail = pColCity.getResourcesAmount("gold") - RENEW_KEEP_GOLD; } catch { }
                    if (avail < fee)
                    {
                        reason = $"殖民地金库不足（可付 {avail} < 续约金 {fee}）";
                    }
                    else
                    {
                        int moved = CommercialStateSystem.MoveResource(pColCity, pSuzHome, "gold", fee);
                        if (moved < fee)
                        {
                            reason = $"续约金支付失败（只付 {moved}/{fee}）";
                        }
                        else
                        {
                            // 续约成功 → 进入新 25 年期限
                            try { pColony.data.set(KeySince, pYear); } catch { }
                            try { pColony.data.set(KeyTermTax, 0); } catch { }
                            try { pColony.data.set(KeyTermUnrest, 0); } catch { }
                            try { pColony.data.set(KeyProgress, 0); } catch { }
                            try { pColony.data.set(KeyLastWarriors, pColCity.status != null ? pColCity.status.warriors_current : 0); } catch { }

                            Renewals++;
                            ExtLog.Info($"Colony: [{pColony.name}] 续约成功：支付 {moved} gold → 宗主国 [{pSuzerain.name}] → 进入 新 25 年 期限（{pYear}–{pYear + COLONY_YEARS} 年；纳贡/离心累计清零）");
                            try { ZongFaZhiExt.Chronicle.Ext1Chronicle.ColonyRenewed(pSuzerain, pColony, moved, pTermTax, pUnrest); } catch { }
                            return;
                        }
                    }
                }

                Abandoned++;
                ExtLog.Info($"Colony: [{pColony.name}] 放弃殖民地（{reason}）→ 独立");
                DoIndependence(pColony, reason);
            }
            catch (Exception e)
            {
                ExtLog.Debug("Colony.RenewalSettlement: " + e.Message);
            }
        }

        /// <summary>宗主国国库 = 各城金库 gold 之和（与金钱外交的「国富」同口径）。</summary>
        private static int TotalGold(Kingdom pKingdom)
        {
            int s = 0;
            try
            {
                List<City> cs = pKingdom.cities;
                if (cs == null) return 0;
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive() || c.kingdom != pKingdom) continue; } catch { continue; }
                    try { s += c.getResourcesAmount("gold"); } catch { }
                }
            }
            catch { }
            return s;
        }

        /// <summary>
        /// 年度「离心事件」→ 离心分（2026-12-15 改：旧「加速独立」事件保留，改作续约用）：
        ///   · 离心分让续约金加价（每分 +5%，最多 +50%）；
        ///   · 离心分 ≥ RENEW_UNREST_REFUSE（12）→ 到期时殖民地拒绝续约 → 独立。
        /// 事件沿用旧清单与分值（君主更替+2 / 无王≥3年+2 / 人口≥宗主国+2 / 军队≥宗主国+1 /
        /// 文化宗教不同+1 / 税重+1 / 繁荣≥70 +1 / 战火+2 / 被劫掠+3(AddUnrest)）。
        /// </summary>
        private static int ComputeUnrest(Kingdom pColony, Kingdom pSuzerain, City pColCity, City pSuzHome, out string pDetail)
        {
            int add = 0;
            var sb = new StringBuilder();

            // ── 宗主国君主更替 / 继承危机 ──
            long lastKing = 0L;
            try { pColony.data.get(KeyKingId, out lastKing, 0L); } catch { }
            long curKing = 0L;
            try { if (pSuzerain.king != null) curKing = pSuzerain.king.getID(); } catch { }
            if (lastKing != 0L && curKing != 0L && curKing != lastKing)
            {
                add += 2;
                sb.Append("、宗主国君主更替+2");
                Events++;
            }
            if (curKing != 0L) { try { pColony.data.set(KeyKingId, curKing); } catch { } }

            // ── 宗主国连续无王 ≥3 年 ──
            bool hasKing = false;
            try { hasKing = pSuzerain.hasKing(); } catch { }
            int noKingYears = 0;
            try { pColony.data.get(KeyNoKingYears, out noKingYears, 0); } catch { }
            if (!hasKing)
            {
                noKingYears++;
                if (noKingYears >= 3)
                {
                    add += 2;
                    sb.Append("、宗主国无王+2");
                    Events++;
                }
            }
            else noKingYears = 0;
            try { pColony.data.set(KeyNoKingYears, noKingYears); } catch { }

            // ── 殖民地人口 ≥ 宗主国人口 ──
            int colPop = 0, suzPop = 0;
            try { colPop = pColCity.getPopulationPeople(); } catch { }
            try { suzPop = pSuzHome.getPopulationPeople(); } catch { }
            if (colPop > 0 && suzPop > 0 && colPop >= suzPop)
            {
                add += 2;
                sb.Append("、殖民地人口≥宗主国+2");
                Events++;
            }

            // ── 殖民地军队 ≥ 宗主国军队 ──
            int colWar = 0, suzWar = 0;
            try { colWar = pColCity.status != null ? pColCity.status.warriors_current : 0; } catch { }
            try { suzWar = pSuzHome.status != null ? pSuzHome.status.warriors_current : 0; } catch { }
            if (colWar > 0 && suzWar > 0 && colWar >= suzWar)
            {
                add += 1;
                sb.Append("、殖民地军队≥宗主国+1");
                Events++;
            }

            // ── 文化 / 宗教不同 ──
            bool diff = false;
            try
            {
                Culture cc = pColony.culture;
                Culture sc = pSuzerain.culture;
                if (cc != null && sc != null && cc != sc) diff = true;
                Religion cr = pColony.religion;
                Religion sr = pSuzerain.religion;
                if (cr != null && sr != null && cr != sr) diff = true;
            }
            catch { }
            if (diff)
            {
                add += 1;
                sb.Append("、文化/宗教不同+1");
                Events++;
            }

            // ── 宗主国税率过重（>25%）──
            float tax = 0f;
            try { tax = pSuzerain.getTaxRateTribute(); } catch { }
            if (tax > 0.25f)
            {
                add += 1;
                sb.Append("、宗主国税重+1");
                Events++;
            }

            // ── 殖民地繁荣度 ≥ 70 ──
            int pros = -1;
            try { pColCity.data.get("ext1_econ_prosperity", out pros, -1); } catch { }
            if (pros >= 70)
            {
                add += 1;
                sb.Append("、殖民地繁荣+1");
                Events++;
            }

            // ── 殖民地处于战争（被攻击 / 战火波及）──
            bool atWar = false;
            try { atWar = pColony.hasEnemies(); } catch { }
            if (atWar)
            {
                add += 2;
                sb.Append("、殖民地战火+2");
                Events++;
            }

            string d = sb.ToString();
            if (d.StartsWith("、", StringComparison.Ordinal)) d = d.Substring(1);
            pDetail = d;
            return add;
        }

        // ═══════════ 纳贡 ═══════════

        private static int PayGoldTribute(Kingdom pColony, City pColCity, Kingdom pSuzerain, City pSuzHome)
        {
            int gold = 0;
            try { gold = pColCity.getResourcesAmount("gold"); } catch { }
            if (gold <= TRIBUTE_KEEP_GOLD) return 0;

            int amount = (int)Math.Floor(gold * TRIBUTE_GOLD_RATIO);
            int maxPay = gold - TRIBUTE_KEEP_GOLD;
            if (amount > maxPay) amount = maxPay;
            if (amount <= 0) return 0;

            int moved = CommercialStateSystem.MoveResource(pColCity, pSuzHome, "gold", amount);
            if (moved <= 0) return 0;

            int total = 0;
            try { pColony.data.get(KeyTribute, out total, 0); } catch { }
            try { pColony.data.set(KeyTribute, total + moved); } catch { }

            // 本期限累计纳贡金（续约金 = 它的一半）
            int termTax = 0;
            try { pColony.data.get(KeyTermTax, out termTax, 0); } catch { }
            try { pColony.data.set(KeyTermTax, termTax + moved); } catch { }

            ExtLog.Info($"Colony: [{pColony.name}] 向宗主国 [{pSuzerain.name}] 纳贡 {moved} gold（金库 {gold} 的 20%，保留 {TRIBUTE_KEEP_GOLD}）");
            return moved;
        }

        private static int PayFoodTribute(City pColCity, City pSuzHome, Kingdom pColony)
        {
            int moved = 0;
            try
            {
                ResType[] types = new ResType[]
                {
                    ResType.Ingredient, ResType.Ingredient_Food, ResType.Food
                };

                var slots = pColCity.getTotalResourceSlots(types);
                if (slots == null) return 0;

                List<string> ids = new List<string>();
                List<int> amounts = new List<int>();
                foreach (CityStorageSlot s in slots)
                {
                    if (s == null) continue;
                    if (string.IsNullOrEmpty(s.id) || s.amount <= 0) continue;
                    if (ids.Contains(s.id)) continue;
                    ids.Add(s.id);
                    amounts.Add(s.amount);
                }

                for (int i = 0; i < ids.Count; i++)
                {
                    int amt = (int)Math.Floor(amounts[i] * (double)TRIBUTE_FOOD_RATIO);
                    if (amt <= 0) continue;
                    moved += CommercialStateSystem.MoveResource(pColCity, pSuzHome, ids[i], amt);
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Colony.PayFoodTribute: " + e.Message);
            }

            if (moved > 0)
            {
                string suzName = "?";
                try { if (pSuzHome.kingdom != null) suzName = pSuzHome.kingdom.name; } catch { }
                try { ExtLog.Info($"Colony: [{pColony.name}] 向宗主国 [{suzName}] 纳贡粮食 {moved}（5%）"); } catch { }
            }
            return moved;
        }

        // ═══════════ 军队输送 ═══════════

        private static int TransferNewWarriors(Kingdom pColony, City pColCity, City pSuzHome)
        {
            int cur = 0;
            try { cur = pColCity.status != null ? pColCity.status.warriors_current : 0; } catch { }
            int last = 0;
            try { pColony.data.get(KeyLastWarriors, out last, 0); } catch { }

            int nw = cur - last;
            if (nw <= 0)
            {
                try { pColony.data.set(KeyLastWarriors, cur); } catch { }
                return 0;
            }

            int target = (int)Math.Floor(nw * ARMY_TRANSFER_RATIO);
            if (target <= 0)
            {
                try { pColony.data.set(KeyLastWarriors, cur); } catch { }
                return 0;
            }

            List<Actor> cands = new List<Actor>();
            try
            {
                foreach (Actor a in pColCity.getUnits())
                {
                    if (a == null || !a.isAlive()) continue;
                    try { if (a.asset != null && a.asset.is_boat) continue; } catch { }
                    if (!a.isWarrior()) continue;
                    if (pColony.king != null && ReferenceEquals(a, pColony.king)) continue;
                    if (pColCity.leader != null && ReferenceEquals(a, pColCity.leader)) continue;
                    cands.Add(a);
                }
            }
            catch { }

            int moved = 0;
            for (int i = 0; i < cands.Count && moved < target; i++)
            {
                try
                {
                    cands[i].joinCity(pSuzHome);
                    moved++;
                }
                catch { }
            }

            int baseline = cur - moved;
            if (baseline < 0) baseline = 0;
            try { pColony.data.set(KeyLastWarriors, baseline); } catch { }

            if (moved > 0)
            {
                ArmySent += moved;
                string suzName = "?";
                try { if (pSuzHome.kingdom != null) suzName = pSuzHome.kingdom.name; } catch { }
                ExtLog.Info($"Colony: [{pColony.name}] 新招军人 {nw} 人 → 20% = {target} 人 → 迁入宗主国 [{suzName}] 军队（实际迁 {moved} 人）");
            }
            return moved;
        }

        // ═══════════ 人口迁移（宗主国 → 殖民地）═══════════

        private static void MigrateFromSuzerain(Kingdom pSuzerain, List<Kingdom> pColonies)
        {
            List<City> rawSuz = pSuzerain.cities;
            if (rawSuz == null || rawSuz.Count == 0) return;
            List<City> suzCities = new List<City>();
            for (int i = 0; i < rawSuz.Count; i++)
            {
                City c = rawSuz[i];
                if (c == null) continue;
                try { if (c.isRekt() || !c.isAlive() || c.kingdom != pSuzerain) continue; } catch { continue; }
                suzCities.Add(c);
            }
            if (suzCities.Count == 0) return;

            // 可接收的殖民地（人口 < 人口上限）
            var receivers = new List<City>();
            var caps = new List<int>();
            for (int i = 0; i < pColonies.Count; i++)
            {
                Kingdom col = pColonies[i];
                if (col == null) continue;
                City cc = CapitalOf(col);
                if (cc == null) continue;

                int pop = 0, cap = 0;
                try { pop = cc.getPopulationPeople(); } catch { }
                try { cap = cc.getPopulationMaximum(); } catch { }
                if (cap > pop)
                {
                    receivers.Add(cc);
                    caps.Add(cap - pop);
                }
            }
            if (receivers.Count == 0) return;

            for (int si = 0; si < suzCities.Count; si++)
            {
                if (!AnyCapacity(caps)) break;

                City sc = suzCities[si];
                if (sc == null) continue;

                Kingdom sk = pSuzerain;

                // ① 超过人口上限 → 迁走总人口 20%
                int pop = 0, max = 0;
                try { pop = sc.getPopulationPeople(); } catch { }
                try { max = sc.getPopulationMaximum(); } catch { }
                if (pop > max && pop > 0)
                {
                    int want = (int)Math.Floor(pop * MIGRATE_POP_RATIO);
                    if (want > 0)
                        MigratePeople(sk, sc, receivers, caps, want, false, "超限 " + pop + "/" + max);
                }

                // ② 有无家可归者 → 迁走无家可归者（受殖民地余量限制）
                int homeless = 0;
                try { homeless = sc.status != null ? sc.status.homeless : 0; } catch { }
                if (homeless > 0)
                {
                    MigratePeople(sk, sc, receivers, caps, homeless, true, "无家可归 " + homeless);
                }
            }
        }

        private static bool AnyCapacity(List<int> pCaps)
        {
            for (int i = 0; i < pCaps.Count; i++) if (pCaps[i] > 0) return true;
            return false;
        }

        /// <summary>从 pFrom 选人迁到殖民地；pHomelessOnly=true 时只迁无家可归者。</summary>
        private static int MigratePeople(Kingdom pFromK, City pFrom, List<City> pReceivers, List<int> pCaps,
                                         int pWant, bool pHomelessOnly, string pWhy)
        {
            if (pWant <= 0) return 0;

            List<Actor> homeless = new List<Actor>();
            List<Actor> others = new List<Actor>();

            try
            {
                foreach (Actor a in pFrom.getUnits())
                {
                    if (a == null || !a.isAlive()) continue;
                    try { if (a.asset != null && a.asset.is_boat) continue; } catch { }
                    if (a.isWarrior()) continue;
                    try { if (a == pFrom.leader) continue; } catch { }
                    try { if (pFromK != null && pFromK.king != null && ReferenceEquals(a, pFromK.king)) continue; } catch { }

                    bool hasHouse = true;
                    try { hasHouse = a.hasHouse(); } catch { }
                    if (!hasHouse) homeless.Add(a);
                    else if (!pHomelessOnly) others.Add(a);
                }
            }
            catch { }

            // 候选顺序：无家可归者优先，其次其他平民
            List<Actor> cands = new List<Actor>();
            for (int i = 0; i < homeless.Count; i++) cands.Add(homeless[i]);
            for (int i = 0; i < others.Count; i++) cands.Add(others[i]);

            int idx = 0;
            int totalMoved = 0;
            int want = pWant;

            for (int ri = 0; ri < pReceivers.Count && want > 0 && idx < cands.Count; ri++)
            {
                int cap = pCaps[ri];
                if (cap <= 0) continue;

                City target = pReceivers[ri];
                int take = Math.Min(want, cap);
                int moved = 0;

                while (moved < take && idx < cands.Count)
                {
                    Actor a = cands[idx++];
                    try
                    {
                        a.joinCity(target);
                        moved++;
                    }
                    catch { }
                }

                pCaps[ri] = cap - moved;
                want -= moved;
                totalMoved += moved;

                if (moved > 0)
                {
                    string fromName = pFromK != null ? pFromK.name : "?";
                    string toName = "?";
                    try { if (target.kingdom != null) toName = target.kingdom.name; } catch { }
                    ExtLog.Info($"Colony: [{fromName}] {pWhy} → 迁 {moved} 人至殖民地 [{toName}]（{target.name}，余量 {pCaps[ri]}）");
                    if (moved >= 10 && pFromK != null)
                    {
                        try { ZongFaZhiExt.Chronicle.Ext1Chronicle.Migration(pFromK, pFrom.name, target.name, moved); } catch { }
                    }
                }
            }

            Migrated += totalMoved;
            return totalMoved;
        }

        // ═══════════ 独立 ═══════════

        private static void DoIndependence(Kingdom pColony, string pReason)
        {
            if (pColony == null || pColony.data == null) return;

            try
            {
                if (pColony.isRekt() || !pColony.isAlive()) return;

                Kingdom suz = StateKindSystem.GetSuzerain(pColony);
                string oldName = pColony.name;

                // ① 解除殖民：清 suzerain 标记
                try
                {
                    pColony.data.set(KeySuzerain, 0L);
                    pColony.data.set(KeyProgress, 0);
                    pColony.data.set(KeyTermTax, 0);
                    pColony.data.set(KeyTermUnrest, 0);
                    pColony.data.set(KeyLastWarriors, 0);
                    pColony.data.set(KeyKingId, 0L);
                    pColony.data.set(KeyNoKingYears, 0);
                }
                catch { }

                try
                {
                    List<City> cs0 = pColony.cities;
                    if (cs0 != null)
                    {
                        for (int i = 0; i < cs0.Count; i++)
                        {
                            City c0 = cs0[i];
                            if (c0 != null && c0.data != null) c0.data.set(KeySuzerain, 0L);
                        }
                    }
                }
                catch { }

                // ② 性质 → 按当地情况：游牧殖民地 → 游牧；农耕殖民地 → 农耕
                StateKind nature = StateKindSystem.ColonyNature(pColony);
                StateKind newKind = nature == StateKind.Nomadic ? StateKind.Nomadic : StateKind.Agrarian;

                try
                {
                    List<City> cs = pColony.cities;
                    if (cs != null)
                    {
                        for (int i = 0; i < cs.Count; i++)
                        {
                            City c = cs[i];
                            if (c == null || c.data == null) continue;
                            StateKindSystem.ForceCityKind(c, newKind);
                        }
                    }
                }
                catch { }

                // 国号：SyncName 会恢复「X国」 / 游牧加后缀
                StateKindSystem.ForceKingdomKind(pColony, newKind);
                if (newKind == StateKind.Nomadic) { try { LivestockSystem.EnsureInitialHerd(pColony); } catch { } }

                // ③ 解盟（真正独立）
                if (suz != null)
                {
                    try
                    {
                        Alliance al = suz.getAlliance();
                        if (al != null && al.hasKingdom(pColony))
                        {
                            al.leave(pColony, true);
                            if (al.kingdoms_list != null && al.kingdoms_list.Count <= 1)
                            {
                                try
                                {
                                    if (World.world.alliances != null)
                                        World.world.alliances.dissolveAlliance(al);
                                }
                                catch { }
                            }
                        }
                    }
                    catch (Exception e) { ExtLog.Debug("Colony.DoIndependence.leave: " + e.Message); }

                    // ④ 好感：和平独立 +10 → 友好
                    try { OpinionSystem.AddDelta(suz, pColony, 10, "殖民地独立"); } catch { }
                }

                Independences++;
                string suzName = suz != null ? suz.name : "?";
                string newName = pColony.name;
                ExtLog.Info($"Colony: [{oldName}] 脱离宗主国 [{suzName}] 独立 → [{newName}]" +
                            $"（{StateKindSystem.Label(newKind)}国；原因：{pReason}；已解盟，关系友好）");

                // 史官：殖民地独立（新朝本纪 + 宗主国本纪 + 全史/简报）
                try
                {
                    string why = "去宗主国";
                    if (!string.IsNullOrEmpty(pReason))
                    {
                        if (pReason.Contains("续约金")) why = "续约金过重";
                        else if (pReason.Contains("离心")) why = "离心拒续";
                        else if (pReason.Contains("金库")) why = "金库不足";
                        else if (pReason.Contains("支付失败")) why = "续约金不继";
                        else if (pReason.Contains("首都")) why = "宗主国失都";
                        else if (pReason.Contains("已亡")) why = "宗主国已亡";
                    }
                    ZongFaZhiExt.Chronicle.Ext1Chronicle.ColonyIndependent(pColony, suz, oldName, why);
                }
                catch { }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Colony.DoIndependence: " + e.Message);
            }
        }

        // ═══════════ 外部事件（RaidSystem 调用）═══════════

        /// <summary>劫掠结算后：殖民地被劫掠 +3；宗主国被劫掠 → 其殖民地各 +3。</summary>
        public static void OnRaidResolved(Kingdom pRaider, Kingdom pTarget, City pTargetCity)
        {
            if (!Enabled || pTarget == null || pTarget.data == null) return;
            try { if (pTarget.isRekt() || !pTarget.isAlive()) return; } catch { return; }

            try
            {
                long sid = 0L;
                try { pTarget.data.get(KeySuzerain, out sid, 0L); } catch { }

                if (sid > 0L)
                {
                    AddUnrest(pTarget, 3, "殖民地被劫掠");
                    return;
                }

                List<Kingdom> cols = FindColonies(pTarget);
                for (int i = 0; i < cols.Count; i++)
                {
                    AddUnrest(cols[i], 3, "宗主国被劫掠");
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Colony.OnRaidResolved: " + e.Message);
            }
        }

        /// <summary>外部事件 → 本期限离心分（2026-12-15：原来的「独立进度 +N」改为离心分；到期时算续约/拒续）。</summary>
        private static void AddUnrest(Kingdom pColony, int pAdd, string pReason)
        {
            try
            {
                if (pColony == null || pColony.data == null) return;
                int u = 0;
                pColony.data.get(KeyTermUnrest, out u, 0);
                u += pAdd;
                pColony.data.set(KeyTermUnrest, u);

                Events++;
                ExtLog.Info($"Colony: [{pColony.name}] 离心 +{pAdd}（{pReason}）→ 本期限离心 {u}");
                if (u >= RENEW_UNREST_REFUSE && u - pAdd < RENEW_UNREST_REFUSE)
                {
                    try { ZongFaZhiExt.Chronicle.Ext1Chronicle.ColonyUnrest(pColony, u); } catch { }
                }
            }
            catch (Exception e) { ExtLog.Debug("Colony.AddUnrest: " + e.Message); }
        }

        // ═══════════ 工具 ═══════════

        public static List<Kingdom> FindColonies(Kingdom pSuzerain)
        {
            var res = new List<Kingdom>();
            if (pSuzerain == null) return res;
            try
            {
                long sid = pSuzerain.getID();
                List<Kingdom> ks = World.world.kingdoms.list;
                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom k = ks[i];
                    if (k == null || k == pSuzerain || k.data == null) continue;
                    try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }

                    long ss = 0L;
                    try { k.data.get(KeySuzerain, out ss, 0L); } catch { }
                    if (ss == sid) res.Add(k);
                }
            }
            catch { }
            return res;
        }

        public static City CapitalOf(Kingdom pKingdom)
        {
            if (pKingdom == null) return null;
            try
            {
                City c = pKingdom.capital;
                if (c != null && c.kingdom == pKingdom) return c;

                List<City> cs = pKingdom.cities;
                if (cs != null)
                {
                    for (int i = 0; i < cs.Count; i++)
                    {
                        City x = cs[i];
                        if (x == null) continue;
                        try { if (x.kingdom != pKingdom) continue; } catch { continue; }
                        try { pKingdom.setCapital(x); } catch { }
                        return x;
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>殖民期限已过年数（0..25）—— UI「殖民期限 N / 25 年」用；不再是独立进度。</summary>
        public static int GetProgress(Kingdom pColony)
        {
            if (pColony == null || pColony.data == null) return 0;
            try
            {
                int since = 0;
                pColony.data.get(KeySince, out since, 0);
                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (since <= 0 || year <= 0) return 0;
                int p = year - since;
                if (p < 0) p = 0;
                if (p > COLONY_YEARS) p = COLONY_YEARS;
                return p;
            }
            catch { return 0; }
        }
    }
}
