using System;
using System.Collections.Generic;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.Cities;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 国家种类（经济形态）。
    ///
    /// ═══ 为什么不是王国资产上的标记 ═══
    ///
    /// 原版的 `KingdomAsset.civ / nomads` 是**种族级**的（人类、精灵各一份），
    /// 没法按王国单独设置；而且 `nomads` 资产本身是「无城游群」，
    /// 没有城市就没有税收、忠诚、军队编制、帝制。
    ///
    /// 所以这里给**每个王国**挂一份独立数据，城市骨架保留，
    /// 种类只影响生产方式（食物、农田、兵源等）。
    /// ═══
    /// </summary>
    public enum StateKind
    {
        /// <summary>农耕：默认。城市依赖农田与粮仓。</summary>
        Agrarian = 0,

        /// <summary>游牧：保留城市，但以畜牧/掠夺为生，不依赖农田。</summary>
        Nomadic = 1,

        /// <summary>商业：希腊城邦式商业城市；小国寡民、以市易为生（需求20）。</summary>
        Commercial = 2,

        /// <summary>殖民地：商业国的殖民城邦；与宗主国同盟、纳贡、25 年后独立（需求21）。</summary>
        Colony = 3,

        /// <summary>据点：王国扩张时建立的小型军事据点（面积 1/10、居民上限 10、可驻军、禁风车/市场）。仅作城市性质。</summary>
        Stronghold = 4
    }

    /// <summary>
    /// 国家种类的判定与存取（第一批 A1–A4；v3 2026-12-15 改为城市性质 + 人口占比）。
    ///
    /// 判定优先级（A3）：
    ///   ① 手动设置（`ext1_state_kind_manual = true`）—— 最高优先
    ///   ② 自动：城市性质 → 按城市人口占比取多数（每年刷新）
    ///
    /// 自动判定规则（2026-12-15 v3）：
    ///   · **城市性质**：每座城市按自己领土的「游牧地形」占比判定
    ///     （荒漠/冻土/山地/雪峰 ≥ 50% → 游牧城市；样本 < 20 格 → 默认农耕城市）
    ///     写入 city.data.ext1_city_kind（城市详情「城市性质」行显示）
    ///   · **国家性质**：把城市人口按城市性质汇总 —— 游牧人口 > 农耕人口 → 游牧国家，
    ///     否则农耕（平局算农耕）
    ///   · 每年（YearlyRefresh）重算城市性质并按人口占比重定国家性质；种类变化会同步国号、补初始牲畜
    ///   · 规则版本 RULE_VERSION 变更时，旧存档的「自动判定」会按新规则重判一次（手动设置不变）
    /// ═══
    /// </summary>
    internal static class StateKindSystem
    {
        // ── 存档键 ──
        public const string KeyKind = "ext1_state_kind";
        public const string KeyManual = "ext1_state_kind_manual";
        /// <summary>D2：游牧国号改造后的原名（用于改回农耕时恢复）。</summary>
        public const string KeyOrigName = "ext1_state_orig_name";
        /// <summary>D2：是否已经改过游牧国号（避免重复加后缀）。</summary>
        public const string KeyNamed = "ext1_state_named";

        // ── 取值 ──
        public const string ValueAgrarian = "agrarian";
        public const string ValueNomadic = "nomadic";
        public const string ValueCommercial = "commercial";
        public const string ValueColony = "colony";
        public const string ValueStronghold = "stronghold";

        // ── 自动判定参数（2026-12-14 调整：荒漠+冻土+山地+雪峰 ≥ 50% → 游牧）──
        /// <summary>游牧地形（荒漠/冻土/山地/雪峰）占比阈值：不小于一半即游牧。</summary>
        public const float PASTORAL_THRESHOLD = 0.50f;
        /// <summary>判别所需的最小样本格数。</summary>
        public const int MIN_TILES = 80;

        // ── 城市性质（2026-12-15 新增）──
        /// <summary>城市性质存档键（city.data）：nomadic / agrarian / commercial。</summary>
        public const string KeyCityKind = "ext1_city_kind";
        /// <summary>城市商业分存档键（诊断用）。</summary>
        public const string KeyCityScore = "ext1_city_kind_score";
        /// <summary>城市性质强制标记（强制商业新邦用）：为 true 时保持商业，不因分数退出。</summary>
        public const string KeyCityForced = "ext1_city_kind_forced";
        /// <summary>判定城市性质所需的最小样本格数。</summary>
        public const int CITY_MIN_TILES = 20;

        // ── 滞回（2026-12-15 用户定：避免人口在 50% 附近时国家性质逐年来回跳）──
        /// <summary>农耕 → 游牧：游牧人口占比要达到 55%。</summary>
        public const float AGRA_TO_NOMAD_RATIO = 0.55f;
        /// <summary>游牧 → 农耕：游牧人口占比跌破 45%。</summary>
        public const float NOMAD_TO_AGRA_RATIO = 0.45f;
        /// <summary>
        /// 判定规则版本。改动判定条件时 +1，
        /// 让旧存档里「自动判定」的国家按新规则重判一次（手动设置的保持不变）。
        /// v3：国家种类改为「城市性质按人口占比取多数」（2026-12-15）。
        /// v4：加「商业」城市性质 + 建城即判 + 单城国才判商业（2026-12-15）。
        /// v5：加「殖民地」性质（需求21；2026-12-15）。
        /// v6：加「据点」城市性质（2026-12-15）。
        /// </summary>
        public const int RULE_VERSION = 6;

        /// <summary>判定规则版本存档键。</summary>
        public const string KeyRuleVersion = "ext1_state_rule_ver";

        public static bool Enabled = true;

        // ── 运行时缓存 ──
        private static readonly Dictionary<long, StateKind> _cache = new Dictionary<long, StateKind>();
        private static readonly HashSet<long> _logged = new HashSet<long>();
        private static int _worldSeed = int.MinValue;

        // ── 统计（诊断） ──
        public static int AgrarianCount, NomadicCount, CommercialCount, ColonyCount, StrongholdCount, ManualCount;

        private static int _lastYear = int.MinValue;

        public static void Reset()
        {
            _cache.Clear();
            _logged.Clear();
            _worldSeed = int.MinValue;
            _lastYear = int.MinValue;
            AgrarianCount = NomadicCount = CommercialCount = ColonyCount = StrongholdCount = ManualCount = 0;
        }

        private static void CheckWorld()
        {
            int seed = 0;
            try { seed = MapBox.current_world_seed_id; } catch { }

            if (seed != _worldSeed)
            {
                _cache.Clear();
                _logged.Clear();
                _worldSeed = seed;
            }
        }

        // ═══════════ 读取 ═══════════

        /// <summary>取王国种类（手动 &gt; 已存档 &gt; 自动兜底）。</summary>
        public static StateKind GetKind(Kingdom pKingdom)
        {
            if (!Enabled || pKingdom == null || pKingdom.data == null) return StateKind.Agrarian;

            try
            {
                CheckWorld();
                long id = pKingdom.getID();

                StateKind cached;
                if (_cache.TryGetValue(id, out cached)) return cached;

                bool manual = IsManual(pKingdom);

                // ② 已存档（含手动设置的）
                string raw = string.Empty;
                try { pKingdom.data.get(KeyKind, out raw, string.Empty); } catch { }

                StateKind kind;
                bool stored = TryParse(raw, out kind);
                if (stored && kind == StateKind.Stronghold) stored = false;   // 据点只做城市性质，国家永不=据点

                int ruleVer = 0;
                try { pKingdom.data.get(KeyRuleVersion, out ruleVer, 0); } catch { }

                // 殖民地：以「宗主国 id」为准，国家性质恒为 殖民地（不参与自动判定）
                if (IsColonyKingdom(pKingdom))
                {
                    _cache[id] = StateKind.Colony;
                    try
                    {
                        pKingdom.data.set(KeyKind, ValueColony);
                        pKingdom.data.set(KeyRuleVersion, RULE_VERSION);
                    }
                    catch { }
                    return StateKind.Colony;
                }

                // 手动设置：永远以存档为准
                // 自动判定：只有规则版本一致才沿用，否则按新规则重判（用于规则调整后刷新旧存档）
                if (stored && (manual || ruleVer == RULE_VERSION))
                {
                    _cache[id] = kind;
                    return kind;
                }

                // ③ 自动兜底：首次判定 / 规则升级后重判，并写入存档
                float ratio, commRatio;
                kind = AutoClassify(pKingdom, null, out ratio, out commRatio);   // 首次 / 规则升级：按多数
                _cache[id] = kind;

                try
                {
                    pKingdom.data.set(KeyKind, ToKey(kind));
                    pKingdom.data.set(KeyRuleVersion, RULE_VERSION);
                }
                catch { }

                // D2：同步国号后缀（游牧加后缀 / 农耕恢复原名）
                SyncName(pKingdom, kind);

                // 需求16：游牧建国 → 生成初始牲畜（3 对）
                if (kind == StateKind.Nomadic) LivestockSystem.EnsureInitialHerd(pKingdom);

                // 规则升级导致的重判：清掉日志去重标记，重新打一遍
                if (stored) _logged.Remove(id);

                LogOnce(pKingdom, kind, ratio, commRatio, false);
                return kind;
            }
            catch
            {
                return StateKind.Agrarian;
            }
        }

        public static bool IsNomadic(Kingdom pKingdom)
        {
            return GetKind(pKingdom) == StateKind.Nomadic;
        }

        /// <summary>城市性质 = 游牧（按城市，不看国家）。</summary>
        public static bool IsNomadicCity(City pCity)
        {
            return GetCityKind(pCity) == StateKind.Nomadic;
        }

        /// <summary>城市性质 = 商业（按城市）。</summary>
        public static bool IsCommercial(City pCity)
        {
            return GetCityKind(pCity) == StateKind.Commercial;
        }

        /// <summary>
        /// 「商业城市是首都」：该国首都是商业城市 → 才强制 1 城上限（用户 2026-12-15 定）。
        ///   · 商业国（单城国）→ 首都即那唯一一城 → true
        ///   · 非首都的商业城（多城国里的商业城市）→ false（不影响国家性质、不触发上限）
        ///   · 刚建国 capital 还没定（null）时：单城且该城商业 → 也算
        /// </summary>
        public static bool IsCommercialCapital(Kingdom pKingdom)
        {
            if (pKingdom == null) return false;
            try
            {
                City cap = pKingdom.capital;
                if (cap != null && cap.kingdom == pKingdom)
                    return GetCityKind(cap) == StateKind.Commercial;

                // 首都未定 / 首都已不在本国：用「有效城」计数（kingdom.cities 可能是脏列表）
                List<City> cs = pKingdom.cities;
                if (cs == null) return false;

                int valid = 0;
                City only = null;
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null) continue;
                    try { if (c.isRekt() || !c.isAlive() || c.kingdom != pKingdom) continue; } catch { continue; }
                    valid++;
                    only = c;
                }
                if (valid == 1 && only != null) return GetCityKind(only) == StateKind.Commercial;
                return false;
            }
            catch { return false; }
        }

        // ═══════════ 殖民地（需求21）═══════════

        /// <summary>是不是「殖民地国家」：以 suzerain 标记（ext1_colony_suzerain &gt; 0）为准。</summary>
        public static bool IsColonyKingdom(Kingdom pKingdom)
        {
            if (pKingdom == null || pKingdom.data == null) return false;
            try
            {
                long sid = 0L;
                pKingdom.data.get(ColonySystem.KeySuzerain, out sid, 0L);
                return sid > 0L;
            }
            catch { return false; }
        }

        /// <summary>城市性质 = 殖民地。</summary>
        public static bool IsColony(City pCity)
        {
            return GetCityKind(pCity) == StateKind.Colony;
        }

        /// <summary>城市性质 = 据点。</summary>
        public static bool IsStronghold(City pCity)
        {
            return GetCityKind(pCity) == StateKind.Stronghold;
        }

        /// <summary>某国拥有的据点数量（按 kingdom.cities 数）。</summary>
        // 同帧缓存：countCities/getMaxCities 的 postfix 每次都调 CountStrongholds（遍历全部城 + 读 data），
        //   原版 AI 高频调 countCities → 大图多城时是热路径。同一帧内结果复用（2026-12-16 性能优化）。
        private static readonly Dictionary<long, int> _shCountFrame = new Dictionary<long, int>();
        private static int _shCountFrameNo = -1;

        public static int CountStrongholds(Kingdom pKingdom)
        {
            if (pKingdom == null) return 0;
            long rid = 0L;
            try
            {
                rid = pKingdom.getID();
                int fc = UnityEngine.Time.frameCount;
                if (fc != _shCountFrameNo)
                {
                    _shCountFrame.Clear();
                    _shCountFrameNo = fc;
                }
                int cached;
                if (_shCountFrame.TryGetValue(rid, out cached)) return cached;
            }
            catch { }

            int n = 0;
            try
            {
                List<City> cs = pKingdom.cities;
                if (cs == null) return 0;
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c.data == null) continue;
                    if (GetCityKind(c) == StateKind.Stronghold) n++;
                }
            }
            catch { }
            try { if (rid != 0L) _shCountFrame[rid] = n; } catch { }
            return n;
        }

        /// <summary>宗主国（按 suzerain id 找；找不到返回 null）。</summary>
        public static Kingdom GetSuzerain(Kingdom pColony)
        {
            if (pColony == null || pColony.data == null) return null;
            try
            {
                long sid = 0L;
                pColony.data.get(ColonySystem.KeySuzerain, out sid, 0L);
                if (sid <= 0L) return null;

                List<Kingdom> ks = World.world.kingdoms.list;
                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom k = ks[i];
                    if (k == null) continue;
                    try { if (k.getID() == sid) return k; } catch { }
                }
            }
            catch { }
            return null;
        }

        /// <summary>殖民地的「当地情况」：游牧殖民地 / 农耕殖民地。</summary>
        public static StateKind ColonyNature(Kingdom pColony)
        {
            if (pColony == null || pColony.data == null) return StateKind.Agrarian;
            try
            {
                string raw = string.Empty;
                pColony.data.get(ColonySystem.KeyNature, out raw, string.Empty);
                if (!string.IsNullOrEmpty(raw) && raw.Trim().ToLowerInvariant() == ValueNomadic)
                    return StateKind.Nomadic;
            }
            catch { }
            return StateKind.Agrarian;
        }

        public static StateKind ColonyNatureOf(City pCity)
        {
            if (pCity == null) return StateKind.Agrarian;
            try
            {
                if (pCity.data != null)
                {
                    string raw = string.Empty;
                    pCity.data.get(ColonySystem.KeyNature, out raw, string.Empty);
                    if (!string.IsNullOrEmpty(raw))
                        return raw.Trim().ToLowerInvariant() == ValueNomadic ? StateKind.Nomadic : StateKind.Agrarian;
                }

                Kingdom k = null;
                try { k = pCity.kingdom; } catch { }
                if (k != null) return ColonyNature(k);
            }
            catch { }
            return StateKind.Agrarian;
        }

        /// <summary>
        /// 城市的「生产形态」：商业 / 游牧 / 农耕 —— 殖民地按其 nature（农耕/游牧）算。
        /// 农田上限、风车禁令等按这个判断。
        /// </summary>
        public static StateKind ProductionKind(City pCity)
        {
            StateKind k = GetCityKind(pCity);
            if (k != StateKind.Colony) return k;
            return ColonyNatureOf(pCity) == StateKind.Nomadic ? StateKind.Nomadic : StateKind.Agrarian;
        }

        /// <summary>按「游牧」对待的国家：游牧国，或 游牧殖民地。</summary>
        public static bool IsNomadicLike(Kingdom pKingdom)
        {
            if (IsNomadic(pKingdom)) return true;
            return IsColonyKingdom(pKingdom) && ColonyNature(pKingdom) == StateKind.Nomadic;
        }

        /// <summary>是否为手动设置（非自动判定）。</summary>
        public static bool IsManual(Kingdom pKingdom)
        {
            if (pKingdom == null || pKingdom.data == null) return false;
            try
            {
                bool b = false;
                pKingdom.data.get(KeyManual, out b, false);
                return b;
            }
            catch { return false; }
        }

        // ═══════════ 手动设置 ═══════════

        /// <summary>手动指定种类（A3 手动优先）。</summary>
        public static bool SetKind(Kingdom pKingdom, StateKind pKind)
        {
            if (pKingdom == null || pKingdom.data == null) return false;

            try
            {
                CheckWorld();
                long id = pKingdom.getID();

                pKingdom.data.set(KeyKind, ToKey(pKind));
                pKingdom.data.set(KeyManual, true);
                _cache[id] = pKind;

                // 国号：游牧 / 商业加后缀；改回农耕恢复原名
                SyncName(pKingdom, pKind);

                // 需求16：游牧建国 → 生成初始牲畜（3 对）
                if (pKind == StateKind.Nomadic) LivestockSystem.EnsureInitialHerd(pKingdom);

                ExtLog.Info($"StateKind: [{pKingdom.name}] 手动设为 {Label(pKind)}");
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("StateKind.SetKind: " + e.Message);
                return false;
            }
        }

        /// <summary>清除手动设置，回到自动判定。</summary>
        public static void ClearManual(Kingdom pKingdom)
        {
            if (pKingdom == null || pKingdom.data == null) return;

            try
            {
                CheckWorld();
                long id = pKingdom.getID();

                pKingdom.data.set(KeyManual, false);
                pKingdom.data.set(KeyKind, string.Empty);
                _cache.Remove(id);

                ExtLog.Info($"StateKind: [{pKingdom.name}] 已清除手动设置");
            }
            catch { }
        }

        // ═══════════ 国号后缀（游牧 / 商业）═══════════

        /// <summary>
        /// 游牧国号后缀候选（D2）。
        /// 按王国 id 取模确定，同一国家稳定。
        /// </summary>
        private static readonly string[] PastoralSuffixes =
        {
            "汗国", "汗国", "汗国", "帐", "庭", "部", "部落"
        };

        /// <summary>
        /// 商业国号后缀候选（需求20）：市 / 城 / 城邦 / 商埠 / 商会 / 寨 / 国。
        /// 按王国 id 取模确定，同一国家稳定。
        /// </summary>
        private static readonly string[] CommercialSuffixes =
        {
            "市", "城", "城邦", "商埠", "商会", "寨", "国"
        };

        /// <summary>
        /// 同步国号：游牧/商业/殖民地加后缀；农耕恢复原名。
        /// 切换种类时会先把旧后缀还原成原名再重新加，避免「梁汗国市」这种叠后缀。
        /// </summary>
        private static void SyncName(Kingdom pKingdom, StateKind pKind)
        {
            try
            {
                if (pKingdom == null || pKingdom.data == null) return;
                if (pKingdom.isRekt() || !pKingdom.isAlive()) return;

                string cur = pKingdom.name;
                if (string.IsNullOrEmpty(cur)) return;

                bool named = false;
                string orig = string.Empty;
                try { pKingdom.data.get(KeyNamed, out named, false); } catch { }
                try { pKingdom.data.get(KeyOrigName, out orig, string.Empty); } catch { }

                // 先把旧后缀还原成原名
                string plain = cur;
                if (named && !string.IsNullOrEmpty(orig)) plain = orig;

                if (plain != cur)
                {
                    plain = NameUniqueness.MakeUnique(pKingdom, plain);
                    pKingdom.setName(plain, true);
                    pKingdom.data.set(KeyNamed, false);
                    pKingdom.data.set(KeyOrigName, string.Empty);
                }

                if (pKind == StateKind.Agrarian || pKind == StateKind.Stronghold)
                {
                    if (plain != cur) ExtLog.Info($"StateKind: [{cur}] 恢复国号 → [{plain}]");
                    if (plain != cur)
                    {
                        try { ZongFaZhiExt.Chronicle.Ext1Chronicle.RenameCountry(pKingdom, cur, plain, $"{cur}复号{plain}。"); } catch { }
                    }
                    return;
                }

                string baseName = plain;
                bool endsGuo = baseName.EndsWith("国", StringComparison.Ordinal);
                if (endsGuo) baseName = baseName.Substring(0, baseName.Length - 1);
                if (string.IsNullOrEmpty(baseName)) return;

                // 殖民地：国号 = 「X殖民地」；原名存为「X国」，独立时恢复
                if (pKind == StateKind.Colony)
                {
                    string colName = baseName + "殖民地";
                    // 国号唯一性：殖民地重名 → 前缀（原名同步带前缀，独立后恢复成「东X国」）
                    string uniqCol = NameUniqueness.MakeUnique(pKingdom, colName);
                    string uniqBase = uniqCol.EndsWith("殖民地", StringComparison.Ordinal)
                        ? uniqCol.Substring(0, uniqCol.Length - 3) : uniqCol;
                    string colOrig = uniqBase + "国";
                    pKingdom.data.set(KeyOrigName, colOrig);
                    pKingdom.data.set(KeyNamed, true);
                    if (uniqCol != plain)
                    {
                        pKingdom.setName(uniqCol, true);
                        ExtLog.Info($"StateKind: [{plain}] 殖民地国号 → [{uniqCol}]");
                        try { ZongFaZhiExt.Chronicle.Ext1Chronicle.RenameCountry(pKingdom, plain, uniqCol, $"{plain}改置殖民地，号曰{uniqCol}。"); } catch { }
                    }
                    return;
                }

                // 游牧沿用旧规则：只改「X国」；商业：任何国名都加后缀
                if (pKind == StateKind.Nomadic && !endsGuo) return;

                string[] pool = pKind == StateKind.Nomadic ? PastoralSuffixes : CommercialSuffixes;
                int idx = (int)(Math.Abs(pKingdom.getID()) % pool.Length);
                string newName = baseName + pool[idx];
                if (newName == plain) return;

                // 国号唯一性：重名 → 前缀；原名同步去掉后缀（带前缀），日后恢复/换性质不丢前缀
                string suffix = pool[idx];
                string uniqName = NameUniqueness.MakeUnique(pKingdom, newName);
                string origStore = plain;
                if (uniqName != newName)
                {
                    origStore = uniqName.EndsWith(suffix, StringComparison.Ordinal)
                        ? uniqName.Substring(0, uniqName.Length - suffix.Length) : uniqName;
                }
                pKingdom.data.set(KeyOrigName, origStore);
                pKingdom.data.set(KeyNamed, true);
                pKingdom.setName(uniqName, true);

                ExtLog.Info($"StateKind: [{plain}] {(pKind == StateKind.Nomadic ? "游牧" : "商业")}国号 → [{uniqName}]");
                try { ZongFaZhiExt.Chronicle.Ext1Chronicle.RenameCountry(pKingdom, plain, uniqName, $"{plain}改号{uniqName}（{(pKind == StateKind.Nomadic ? "游牧" : "商业")}）。"); } catch { }
            }
            catch (Exception e)
            {
                ExtLog.Debug("StateKind.SyncName: " + e.Message);
            }
        }

        /// <summary>兼容旧入口：按游牧规则改国号。</summary>
        public static void ApplyNomadName(Kingdom pKingdom)
        {
            SyncName(pKingdom, StateKind.Nomadic);
        }

        /// <summary>兼容旧入口：恢复原名。</summary>
        public static void RestoreAgrarianName(Kingdom pKingdom)
        {
            SyncName(pKingdom, StateKind.Agrarian);
        }

        // ═══════════ 城市性质（2026-12-15；v4 加商业）═══════════

        /// <summary>
        /// 取城市性质：读 city.data.ext1_city_kind；没有就先算一次并写入。
        /// </summary>
        public static StateKind GetCityKind(City pCity)
        {
            if (pCity == null || pCity.data == null) return StateKind.Agrarian;

            try
            {
                string raw = string.Empty;
                pCity.data.get(KeyCityKind, out raw, string.Empty);

                StateKind kind;
                if (TryParse(raw, out kind)) return kind;

                return RefreshCityKind(pCity);
            }
            catch { return StateKind.Agrarian; }
        }

        /// <summary>
        /// 重算城市性质并写入 city.data：
        ///   · 先算商业分（地理分 + 养成分）与地形（游牧地形占比）
        ///   · 商业：当前是商业 → 总分 ≥ 45 保持；否则总分 ≥ 60 进入
        ///   · 其余 → 按地形（游牧地形 ≥ 50% 游牧，否则农耕）
        /// </summary>
        public static StateKind RefreshCityKind(City pCity)
        {
            return RefreshCityKind(pCity, false);
        }

        /// <summary>重算城市性质；pFounding=true 用于「建城即判」（地理分 ≥ 50 → 商业）。</summary>
        public static StateKind RefreshCityKind(City pCity, bool pFounding)
        {
            if (pCity == null || pCity.data == null) return StateKind.Agrarian;

            try
            {
                StateKind cur = StateKind.Agrarian;
                string raw = string.Empty;
                try { pCity.data.get(KeyCityKind, out raw, string.Empty); } catch { }
                bool hasCur = TryParse(raw, out cur);

                bool forced = false;
                try { pCity.data.get(KeyCityForced, out forced, false); } catch { }

                // 殖民地：城市性质恒为「殖民地」（不参与商业分/地形重算）
                if (hasCur && cur == StateKind.Colony) return StateKind.Colony;

                // 据点：城市性质恒为「据点」（不参与商业分/地形重算）
                if (hasCur && cur == StateKind.Stronghold) return StateKind.Stronghold;
                try
                {
                    if (pCity.kingdom != null && IsColonyKingdom(pCity.kingdom))
                    {
                        pCity.data.set(KeyCityKind, ValueColony);
                        return StateKind.Colony;
                    }
                }
                catch { }

                CommercialCitySystem.Score score = CommercialCitySystem.Calculate(pCity);

                float pastoralRatio;
                StateKind terrain = TerrainKindOfCached(pCity, out pastoralRatio);

                StateKind kind;
                if (forced)
                {
                    kind = StateKind.Commercial;
                }
                else if (pFounding)
                {
                    kind = score.Geo >= CommercialCitySystem.GEO_FOUND_THRESHOLD ? StateKind.Commercial : terrain;
                }
                else if (hasCur && cur == StateKind.Commercial)
                {
                    kind = score.Total >= CommercialCitySystem.KEEP_THRESHOLD ? StateKind.Commercial : terrain;
                }
                else
                {
                    kind = score.Total >= CommercialCitySystem.ENTER_THRESHOLD ? StateKind.Commercial : terrain;
                }

                pCity.data.set(KeyCityKind, ToKey(kind));
                try { pCity.data.set(KeyCityScore, score.Total); } catch { }
                return kind;
            }
            catch { return StateKind.Agrarian; }
        }

        // 地形分缓存（2026-12-16）：TerrainKindOf 遍历城全部 zone/tile（大城上千格），每年每城重算 → StateKind 年度 45ms。
        //   地形变化很慢：同城 zone 数不变时 3 年内复用（World seed 变化清缓存）。
        private struct TerrainCacheEntry
        {
            public int zones;
            public int year;
            public StateKind kind;
            public float ratio;
        }
        private static readonly Dictionary<long, TerrainCacheEntry> _terrainCache = new Dictionary<long, TerrainCacheEntry>();
        private static int _terrainCacheSeed = int.MinValue;
        private const int TERRAIN_CACHE_YEARS = 3;

        private static StateKind TerrainKindOfCached(City pCity, out float pRatio)
        {
            pRatio = 0f;
            try
            {
                int seed = 0;
                try { seed = MapBox.current_world_seed_id; } catch { }
                if (seed != _terrainCacheSeed)
                {
                    _terrainCacheSeed = seed;
                    _terrainCache.Clear();
                }

                long id = pCity.getID();
                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                int zc = pCity.zones != null ? pCity.zones.Count : 0;

                TerrainCacheEntry e;
                if (_terrainCache.TryGetValue(id, out e) && e.zones == zc && e.year > 0 && year > 0
                    && year - e.year <= TERRAIN_CACHE_YEARS && year >= e.year)
                {
                    pRatio = e.ratio;
                    return e.kind;
                }

                StateKind k = TerrainKindOf(pCity, out pRatio);
                _terrainCache[id] = new TerrainCacheEntry { zones = zc, year = year, kind = k, ratio = pRatio };
                return k;
            }
            catch { return TerrainKindOf(pCity, out pRatio); }
        }

        /// <summary>强制设置城市性质（建城即判用），并写档。</summary>
        public static void ForceCityKind(City pCity, StateKind pKind)
        {
            ForceCityKind(pCity, pKind, false);
        }

        /// <summary>强制设置城市性质；pForced=true 表示强制商业（不因分数退出，用于强制商业的新邦）。</summary>
        public static void ForceCityKind(City pCity, StateKind pKind, bool pForced)
        {
            if (pCity == null || pCity.data == null) return;
            try
            {
                pCity.data.set(KeyCityKind, ToKey(pKind));
                pCity.data.set(KeyCityForced, pForced && pKind == StateKind.Commercial);
            }
            catch { }
        }

        /// <summary>强制设置国家性质（建城即判单城国 / 强制商业新邦用），含国号同步。</summary>
        public static void ForceKingdomKind(Kingdom pKingdom, StateKind pKind)
        {
            if (pKingdom == null || pKingdom.data == null) return;
            try
            {
                long id = pKingdom.getID();
                pKingdom.data.set(KeyKind, ToKey(pKind));
                pKingdom.data.set(KeyRuleVersion, RULE_VERSION);
                _cache[id] = pKind;
                SyncName(pKingdom, pKind);
                _logged.Remove(id);

                if (pKind == StateKind.Nomadic) LivestockSystem.EnsureInitialHerd(pKingdom);
            }
            catch (Exception e)
            {
                ExtLog.Debug("StateKind.ForceKingdomKind: " + e.Message);
            }
        }

        /// <summary>
        /// 地形判定（纯地形）：游牧地形占比 ≥ 50% → 游牧，否则农耕。
        /// 样本 < 20 格 → 农耕。
        /// </summary>
        public static StateKind TerrainKindOf(City pCity, out float pPastoralRatio)
        {
            pPastoralRatio = 0f;
            if (pCity == null || pCity.zones == null) return StateKind.Agrarian;

            try
            {
                int total = 0;
                int harsh = 0;

                List<TileZone> zones = pCity.zones;
                for (int zi = 0; zi < zones.Count; zi++)
                {
                    TileZone z = zones[zi];
                    if (z == null || z.tiles == null) continue;

                    WorldTile[] tiles = z.tiles;
                    for (int ti = 0; ti < tiles.Length; ti++)
                    {
                        WorldTile t = tiles[ti];
                        if (t == null) continue;

                        TileTypeBase ty = t.main_type;
                        if (ty == null) continue;
                        if (ty.liquid || ty.ocean) continue;

                        total++;
                        if (IsPastoralTile(t)) harsh++;
                    }
                }

                if (total < CITY_MIN_TILES) return StateKind.Agrarian;

                pPastoralRatio = (float)harsh / total;
                return pPastoralRatio >= PASTORAL_THRESHOLD ? StateKind.Nomadic : StateKind.Agrarian;
            }
            catch
            {
                return StateKind.Agrarian;
            }
        }

        // ═══════════ 自动判定 ═══════════

        /// <summary>
        /// 国家种类 = 「城市性质按人口占比取多数」（2026-12-15 用户定；v4 加商业）：
        ///   · 城市性质：商业（商业分）/ 游牧（地形）/ 农耕
        ///   · 国家性质：城市人口按性质汇总取多数（55% 进入 / 45% 保持，带滞回）
        ///   · **只有单城国才能判商业国**（多城国不判商业）
        /// </summary>
        private static StateKind AutoClassify(Kingdom pKingdom, StateKind? pCurrent,
            out float pPastoralRatio, out float pCommercialRatio)
        {
            pPastoralRatio = 0f;
            pCommercialRatio = 0f;

            try
            {
                if (IsColonyKingdom(pKingdom)) return StateKind.Colony;

                List<City> cities = pKingdom.cities;
                if (cities == null || cities.Count == 0) return StateKind.Agrarian;

                int popAgr = 0, popNom = 0, popCom = 0, popTotal = 0;
                int validCities = 0;

                for (int ci = 0; ci < cities.Count; ci++)
                {
                    City c = cities[ci];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive() || c.kingdom != pKingdom) continue; } catch { continue; }

                    StateKind cityKind = RefreshCityKind(c);
                    // ★ 据点不计入「城市数」（单城国判定 / 国家性质人口桶都用不上它）
                    if (cityKind == StateKind.Stronghold) continue;

                    validCities++;   // ★ 只数真正属于本国的城：kingdom.cities 在换主后可能还没重建（脏列表）

                    int pop = 0;
                    try { pop = c.getPopulationPeople(); } catch { }
                    if (pop < 0) pop = 0;

                    popTotal += pop;
                    if (cityKind == StateKind.Nomadic) popNom += pop;
                    else if (cityKind == StateKind.Commercial) popCom += pop;
                    else popAgr += pop;
                }

                if (popTotal <= 0) return StateKind.Agrarian;

                // ★ 单城国判定用「有效城数」：占领/拆殖民地后 kingdom.cities 是脏列表（还挂着刚拆出去/刚占的城），
                //   用原始 cities.Count 会把单城国误判成多城国 → 商业国被打回农耕。
                bool single = validCities == 1;
                float sAgr = (float)popAgr / popTotal;
                float sNom = (float)popNom / popTotal;
                float sCom = single ? (float)popCom / popTotal : 0f;

                pPastoralRatio = sNom;
                pCommercialRatio = (float)popCom / popTotal;

                // 候选：三选一（多城国排除商业）
                StateKind best = StateKind.Agrarian;
                float bestShare = sAgr;
                if (sNom > bestShare) { best = StateKind.Nomadic; bestShare = sNom; }
                if (sCom > bestShare) { best = StateKind.Commercial; bestShare = sCom; }

                const float ENTER = 0.55f;
                const float KEEP = 0.45f;

                if (pCurrent.HasValue)
                {
                    StateKind cur = pCurrent.Value;
                    bool curAllowed = !(cur == StateKind.Commercial && !single);
                    float curShare = cur == StateKind.Commercial ? sCom : (cur == StateKind.Nomadic ? sNom : sAgr);

                    if (curAllowed && curShare >= KEEP) return cur;

                    if (bestShare >= ENTER && best != cur) return best;

                    if (curAllowed) return cur;
                    return best;
                }

                return best;
            }
            catch
            {
                return StateKind.Agrarian;
            }
        }

        // ═══════════ 年度刷新（城市性质 + 国家性质）═══════════

        /// <summary>
        /// 每年一次：重算所有城市性质；对「非手动」的国家按城市人口占比重定国家性质。
        /// 种类变了 → 改存档、同步国号、游牧则补初始牲畜、重新记日志。
        /// </summary>
        public static void YearlyRefresh()
        {
            try
            {
                if (World.world == null || World.world.kingdoms == null) return;

                List<Kingdom> list = World.world.kingdoms.list;
                if (list == null) return;

                for (int i = 0; i < list.Count; i++)
                {
                    Kingdom k = list[i];
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }

                    // 殖民地：性质由 ColonySystem 管理（纳贡/独立），不参与年度重判
                    if (IsColonyKingdom(k)) continue;

                    // 先确保已有判定（含旧规则迁移）
                    StateKind old = GetKind(k);

                    // 城市性质年度重算（地形可能被改变）
                    List<City> cities = k.cities;
                    if (cities != null)
                    {
                        for (int ci = 0; ci < cities.Count; ci++)
                        {
                            City c = cities[ci];
                            if (c == null || c.data == null) continue;
                            try { if (c.isRekt() || !c.isAlive() || c.kingdom != k) continue; } catch { continue; }
                            RefreshCityKind(c);
                        }
                    }

                    if (IsManual(k)) continue;   // 手动设置不被自动刷新覆盖

                    float ratio, commRatio;
                    StateKind kind = AutoClassify(k, old, out ratio, out commRatio);   // 年度刷新：带滞回（55% / 45%）

                    if (kind == old) continue;

                    long id = k.getID();
                    try
                    {
                        k.data.set(KeyKind, ToKey(kind));
                        k.data.set(KeyRuleVersion, RULE_VERSION);
                    }
                    catch { }
                    _cache[id] = kind;

                    SyncName(k, kind);
                    if (kind == StateKind.Nomadic) LivestockSystem.EnsureInitialHerd(k);

                    _logged.Remove(id);
                    LogOnce(k, kind, ratio, commRatio, false);
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("StateKind.YearlyRefresh: " + e.Message);
            }
        }
        /// <summary>
        /// 该格是否属于「荒漠 / 冻土 / 山地 / 雪峰」（游牧地形）。
        /// 主地形与顶层地形都看（沙漠、冻土是顶层地形；山地、雪峰是基础地形）。
        /// </summary>
        private static bool IsPastoralTile(WorldTile pTile)
        {
            try
            {
                TileTypeBase main = pTile.main_type;
                TileTypeBase cur = pTile.Type;

                if (IsPastoralType(main)) return true;
                if (cur != null && cur != main && IsPastoralType(cur)) return true;
            }
            catch { }
            return false;
        }

        private static bool IsPastoralType(TileTypeBase pType)
        {
            if (pType == null) return false;

            try
            {
                string id = pType.id;
                if (!string.IsNullOrEmpty(id) && PastoralTileIds.Contains(id)) return true;

                string biome = pType.biome_id;
                if (!string.IsNullOrEmpty(biome) && PastoralBiomeIds.Contains(biome)) return true;
            }
            catch { }

            return false;
        }

        /// <summary>游牧地形 id：荒漠 / 冻土 / 山地 / 雪峰。</summary>
        private static readonly HashSet<string> PastoralTileIds = new HashSet<string>
        {
            "desert_low", "desert_high",
            "permafrost_low", "permafrost_high",
            "frozen_low", "frozen_high",
            "hills", "snow_hills",
            "mountains", "summit",
            "snow_block", "snow_summit", "snow_sand"
        };

        /// <summary>游牧生物群系：荒漠 / 冻原 / 山地。</summary>
        private static readonly HashSet<string> PastoralBiomeIds = new HashSet<string>
        {
            "biome_desert", "biome_permafrost", "biome_hill"
        };

        // ═══════════ 周期刷新 ═══════════

        /// <summary>
        /// 每帧调用（内部节流）：给尚未判定的王国做一次自动判定。
        /// 只做「首次判定」，不做转化（A4）。
        /// </summary>
        public static void Tick()
        {
            if (!Enabled) return;

            try
            {
                CheckWorld();
                if (World.world == null || World.world.kingdoms == null) return;

                // 年度刷新：城市性质重算 + 国家性质按城市人口占比重定
                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (year != _lastYear)
                {
                    _lastYear = year;
                    YearlyRefresh();
                    // 国号唯一性巡检（兜底：本体改朝/称帝/篡位/复国/旧档留下的重名）
                    try { NameUniqueness.EnsureAllUnique(); } catch { }
                }

                List<Kingdom> list = World.world.kingdoms.list;
                if (list == null) return;

                for (int i = 0; i < list.Count; i++)
                {
                    Kingdom k = list[i];
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt()) continue; } catch { }

                    GetKind(k);   // 未判定的会在这里自动判定并写档
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("StateKind.Tick: " + e.Message);
            }
        }

        // ═══════════ 诊断 / 统计 ═══════════

        public static void RefreshCounts()
        {
            AgrarianCount = NomadicCount = ManualCount = 0;

            try
            {
                if (World.world == null || World.world.kingdoms == null) return;

                List<Kingdom> list = World.world.kingdoms.list;
                if (list == null) return;

                for (int i = 0; i < list.Count; i++)
                {
                    Kingdom k = list[i];
                    if (k == null || k.data == null) continue;

                    StateKind kind = GetKind(k);
                    if (kind == StateKind.Nomadic) NomadicCount++;
                    else if (kind == StateKind.Commercial) CommercialCount++;
                    else if (kind == StateKind.Colony) ColonyCount++;
                    else AgrarianCount++;

                    if (IsManual(k)) ManualCount++;
                }
            }
            catch { }
        }

        private static void LogOnce(Kingdom pKingdom, StateKind pKind, float pPastoralRatio, float pCommercialRatio, bool pFromManual)
        {
            try
            {
                long id = pKingdom.getID();
                if (!_logged.Add(id)) return;

                ExtLog.Info($"StateKind: [{pKingdom.name}] 自动判定 = {Label(pKind)}" +
                            $"（游牧人口 {pPastoralRatio * 100f:0}%，商业人口 {pCommercialRatio * 100f:0}%；" +
                            $"城市性质按 商业分/地形）");
            }
            catch { }
        }

        // ═══════════ 工具 ═══════════

        public static string ToKey(StateKind pKind)
        {
            if (pKind == StateKind.Nomadic) return ValueNomadic;
            if (pKind == StateKind.Commercial) return ValueCommercial;
            if (pKind == StateKind.Colony) return ValueColony;
            if (pKind == StateKind.Stronghold) return ValueStronghold;
            return ValueAgrarian;
        }

        public static bool TryParse(string pRaw, out StateKind pKind)
        {
            pKind = StateKind.Agrarian;
            if (string.IsNullOrEmpty(pRaw)) return false;

            string s = pRaw.Trim().ToLowerInvariant();
            if (s == ValueAgrarian) { pKind = StateKind.Agrarian; return true; }
            if (s == ValueNomadic) { pKind = StateKind.Nomadic; return true; }
            if (s == ValueCommercial) { pKind = StateKind.Commercial; return true; }
            if (s == ValueColony) { pKind = StateKind.Colony; return true; }
            if (s == ValueStronghold) { pKind = StateKind.Stronghold; return true; }
            return false;
        }

        public static string Label(StateKind pKind)
        {
            switch (pKind)
            {
                case StateKind.Nomadic: return "游牧";
                case StateKind.Commercial: return "商业";
                case StateKind.Colony: return "殖民地";
                case StateKind.Stronghold: return "据点";
                case StateKind.Agrarian: return "农耕";
                default: return pKind.ToString();
            }
        }
    }
}
