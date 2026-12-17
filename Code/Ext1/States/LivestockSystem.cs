using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 需求16：畜牧系统。
    ///
    /// ═══ 用户定的规则 ═══
    ///
    ///   ① 可畜牧物种：调查里「两星及以上」——绵羊/牛/山羊/羊驼/鸡/兔/水牛/鸵鸟/水豚
    ///   ② 动物可归属于城市，成为「牲畜」
    ///   ③ 游牧国家建立时：从国家地形里挑物种，自动创建 3 对（公母各一）初始牲畜
    ///   ④ 打猎：野生动物首次被打死时，25% 概率改为「捕获」→ 归入攻击者所属城市的牲畜
    ///   ⑤ 畜养牲畜生育率 = 野生的 2 倍
    ///   ⑥ 每年：每种牲畜若数量增加，淘汰「增加量的一半」，成为食物
    ///        食物产出 = 普通打猎的 5 倍
    ///   ⑦ 有归属的动物不会离开所属城市的范围
    ///   ⑧ 游牧放弃城市时，牲畜随居民一起迁徙
    ///
    /// ═══ 数据模型 ═══
    ///
    ///   不设 actor.city（否则会被当成市民：算人口、分职业、吃粮…）。
    ///   归属只落在 actor 自定义数据里：
    ///     ext1_livestock_city  = 所属城市 id（>0 即牲畜）
    ///     ext1_livestock_species = 物种 id（冗余，便于统计）
    ///
    /// ═══ 食物产出口径（2026-12-15 修正，用户定）═══
    ///
    ///   原版打猎：击杀瞬间猎人 `addNutritionFromEating(70)`（+70 营养），
    ///   同时尸体产出 meat 资源：`clamp(amount × (massKG/drop_per_mass + 1), 1, drop_max)`
    ///   —— meat 的 drop_per_mass=50、drop_max=30、amount=1；massKG≈mass_2。
    ///   各物种捕猎肉量：羊2 / 牛12 / 山羊1 / 羊驼2 / 鸡1 / 兔1 / 水牛14 / 鸵鸟3 / 水豚2。
    ///
    ///   本系统淘汰一头牲畜 = **5 × 捕猎该物种的 meat 量**（例：羊 5×2=10、牛 5×12=60），
    ///   直接进粮仓（meat 资源）。
    ///   牲畜定价 = 宰杀产肉量 × 6（gold）。
    /// ═══
    /// </summary>
    internal static class LivestockSystem
    {
        // ── 存档键 ──
        public const string KeyOwnerCity = "ext1_livestock_city";
        public const string KeyOwnerSpecies = "ext1_livestock_species";
        public const string KeyInitDone = "ext1_livestock_init";

        public static bool Enabled = true;

        // ── 可畜牧物种（调查推荐两星及以上）──
        public static readonly HashSet<string> EligibleSpecies = new HashSet<string>
        {
            "sheep", "cow", "goat", "alpaca", "chicken",
            "rabbit", "buffalo", "ostrich", "capybara"
        };

        // ── 生物群系 → 该群系可能出现的可畜牧物种 ──
        private static readonly Dictionary<string, string[]> BiomeSpecies = new Dictionary<string, string[]>
        {
            { "biome_grass",     new[] { "sheep", "chicken", "rabbit" } },
            { "biome_savanna",   new[] { "buffalo", "ostrich" } },
            { "biome_rocklands", new[] { "goat", "alpaca" } },
            { "biome_birch",     new[] { "sheep", "rabbit" } },
            { "biome_clover",    new[] { "rabbit", "cow" } },
            { "biome_swamp",     new[] { "capybara" } },
            { "biome_mushroom",  new[] { "sheep" } }
        };

        public const string DefaultSpecies = "sheep";

        // ── 数值（用户 2026-12-15 确认版）──
        // 宰杀产肉 = 5 × 该物种「普通捕猎可得 meat」（不是 5× 营养）。
        /// <summary>淘汰产出 = 普通捕猎该物种可得 meat 的倍数（用户定 5 倍）。</summary>
        public const int SLAUGHTER_HUNT_MULTIPLIER = 5;
        /// <summary>牲畜定价（gold）= 宰杀产肉量 × 6（用户 2026-12-15 定）。</summary>
        public const int LIVESTOCK_PRICE_MULTIPLIER = 6;
        /// <summary>
        /// 普通捕猎 1 头该物种可得 meat（原版 getResourcesFromActor 公式：
        /// clamp(amount × (massKG/drop_per_mass + 1), 1, drop_max)；meat: drop_per_mass=50、drop_max=30、amount=1）。
        /// </summary>
        public static readonly Dictionary<string, int> HuntMeatBySpecies = new Dictionary<string, int>
        {
            { "sheep", 2 }, { "cow", 12 }, { "goat", 1 }, { "alpaca", 2 },
            { "chicken", 1 }, { "rabbit", 1 }, { "buffalo", 14 }, { "ostrich", 3 },
            { "capybara", 2 }
        };
        /// <summary>每年淘汰「数量增加」的比例（一半）。</summary>
        public const float CULL_RATIO = 0.5f;
        /// <summary>
        /// 2026-12-16 用户定：每年按存栏比例出栏（8%）。
        /// 2026-12-16 晚修正（用户反馈「牲畜不增反降」）：**删掉「净增一半」规则** ——
        ///   它会把刚捕获成对（2 头）或刚出生的小群（2 头 → 出 1 头）杀成单头，永远无法繁殖；
        ///   游牧初始 6 头也会被「当增量」砍半。现在纯按存栏 8%，且至少保留 2 头种畜（小群 ≤12 不出栏）。
        /// </summary>
        public const float STOCK_CULL_RATIO = 0.08f;
        /// <summary>打猎捕获概率（用户定 25%）。</summary>
        public const float CAPTURE_CHANCE = 0.25f;
        /// <summary>游牧建国初始牲畜对数（3 对）。</summary>
        public const int INIT_PAIRS = 3;

        /// <summary>
        /// 2026-12-16 晚：单城单物种牲畜软上限（达到后不再繁殖，防爆群）。
        /// 原版动物无城时要求「所在 chunk 单位数 < 4」才算私密繁殖地 → 城里居民密集永远不繁殖；
        /// 我们在 LivestockPatch.isPlacePrivateForBreeding 里把牲畜改成按此上限判定。
        /// </summary>
        public const int HERD_SOFT_CAP = 20;

        /// <summary>
        /// 领地/配对检查间隔（秒）。
        /// 2026-12-16 晚：6s → 1s —— 192 年局发现「配对远(>6)」一直 6~12/12 不降：羊速度 6 格/秒，
        ///   6 秒内能走散 30+ 格，6 秒一次的靠拢根本留不住配对，交配链（需持续贴近 ~10-20 秒）总被拉散。
        ///   改为每 1 秒扫描（全单位扫一遍开销很小），交配期把两只钉在一起。
        /// </summary>
        private const float TERRITORY_INTERVAL = 1f;

        /// <summary>原版动物交配任务名（tryStartBreeding 设置）。</summary>
        private const string MateTaskId = "sexual_reproduction_outside";
        /// <summary>交配任务「卡死」判定距离（仅诊断）：与 lover 相距超过此格数视为异常（原版交配要求距离 ≤1）。</summary>
        private const float MATE_STUCK_DIST = 12f;
        /// <summary>交配任务「卡死」判定超时（秒）：在交配任务里超过此时间仍没走到 lover 身边 → 清理重来。</summary>
        private const float MATE_STUCK_SECONDS = 20f;
        /// <summary>
        /// 交配任务总超时（秒）：正常交配链 ~10-20 秒；超过 45 秒不管距离远近都视为卡死（2026-12-16 晚：
        ///   142 年局发现后期固定有 3 只长期停在交配任务里、距离已被钉到 ≤1.5 但仍不完成、永不生出 → 加总超时兜底）。
        /// </summary>
        private const float MATE_ABSOLUTE_SECONDS = 45f;
        /// <summary>
        /// 2026-12-16 晚：配对靠拢距离 —— 有配偶的牲畜若与 lover 相距超过此格数（正常交配要求 ≤1），
        ///   每 6 秒把其中一只拉到 lover 身边。142 年局：交配任务 6 个里 5 个相距 26~86 格（配偶在城内被分散），
        ///   交配链走不完 → 出生极低；靠拢后配对能稳定走到一起。
        /// </summary>
        private const float MATE_NEAR_DIST = 6f;
        /// <summary>交配任务进行中时两只的最大允许距离（超过就拉回同 tile 并清移动目标，钉在一起）。</summary>
        private const float MATE_HOLD_DIST = 1.5f;

        /// <summary>
        /// 2026-12-16 晚：放牧半径 —— 允许牲畜到所属城外围 N 圈 zone 吃草。
        /// 152 年局 LivestockDiag 显示营养不足周期性飙到 24-30/40 头（城内的草被吃光）。
        /// 2026-12-16 晚（用户定）：改「吃草效率」解决（一块草提供更多营养），放牧默认关（=0，保持「不离开城范围」原设定）；
        ///   若要临时开回放牧可改回 1。
        /// </summary>
        private const int GRAZE_ZONE_RINGS = 0;

        /// <summary>
        /// 2026-12-16 晚（用户定）：牲畜吃草营养倍率 —— 原版一块草 tile 给 30 营养（TileTypeBase.nutrition），
        ///   羊产仔门槛 nutrition_cost_new_baby=50；城里草被啃光 → 营养不足 → 不繁殖。
        ///   2026-12-16 晚：×3 → **×5**（30→150，一块草直接吃满）——×3 后小城（~380 tiles）的 6 头羊仍周期性营养不足 5-7/13。
        /// </summary>
        public const float GRAZE_NUTRITION_MULTIPLIER = 5f;

        // ── 运行态 ──
        private static int _year = int.MinValue;
        private static int _worldSeed = int.MinValue;
        private static bool _hasBaseline;
        private static float _nextTerritory;
        private static readonly Dictionary<string, int> _lastCounts = new Dictionary<string, int>();
        private static readonly HashSet<long> _logged = new HashSet<long>();
        /// <summary>交配任务计时（actorId → 首次观察到该任务的 realtime），用于判卡死（2026-12-16 晚）。</summary>
        private static readonly Dictionary<long, float> _mateSince = new Dictionary<long, float>();
        private static System.Random _rng = new System.Random();

        // ── 统计 ──
        public static int SpawnedInitial, Captured, Culled, FoodProduced, Relocated, Migrated;
        /// <summary>交配任务卡死被清理的次数（2026-12-16 晚）。</summary>
        public static int Recovered;
        /// <summary>配对靠拢拉动的次数（2026-12-16 晚）。</summary>
        public static int MatePulled;
        /// <summary>交配期被钉回同格的次数（2026-12-16 晚）。</summary>
        public static int HeldInMate;
        /// <summary>牲畜自然死亡计数（2026-12-16 晚，诊断用）。</summary>
        public static int Deaths;
        /// <summary>牲畜吃城市存粮的次数 / 消耗的食物单位数（2026-12-16 晚）。</summary>
        public static int Fed, FoodEaten;

        // ── 繁殖漏斗（2026-12-16 晚，诊断：定位「后期出生停」卡在哪一级）──
        /// <summary>交配链启动次数（setTask sexual_reproduction_outside）。</summary>
        public static int MateStarts;
        /// <summary>交配动作成功次数（BehAnimalBreedingTime 返回 Continue，即已走到 ≤1 格并完成 1 轮）。</summary>
        public static int MatingActs;
        /// <summary>受孕检查次数（checkForBabies 被调用）。</summary>
        public static int BabyChecks;
        /// <summary>成功受孕次数（牲畜被加上 pregnant 状态）。</summary>
        public static int Pregnancies;
        /// <summary>牲畜出生次数（BabyMaker.makeBaby 且幼崽归入牲畜）。</summary>
        public static int Births;

        // ── 人工配种（2026-12-16 晚）──
        /// <summary>
        /// 每年对「有配偶 + 雌 + 双方可繁殖」的牲畜按此概率直接受孕（绕过原版交配链）。
        /// 原因：141 年局漏斗显示原版交配链在圈养+城内环境不可靠：启动 57 次仅受孕 11 次（19%），
        ///   且年 60 后彻底不再启动（交配任务 0、出生定格 21）；仅靠原版链，出生 ~2/年，
        ///   抵不过 出栏 8%（群 30 时 2.4/年）+ 自然死 → 群必缓降。
        /// </summary>
        public const float ARTIFICIAL_BREED_CHANCE = 0.7f;
        /// <summary>人工配种受孕次数（2026-12-16 晚）。</summary>
        public static int ArtBred;

        public static void NoteMateStart() { MateStarts++; }
        public static void NoteMatingAct() { MatingActs++; }
        public static void NoteBabyCheck() { BabyChecks++; }
        public static void NotePregnancy() { Pregnancies++; }
        public static void NoteBirth() { Births++; }

        // ── 城市存粮喂养（2026-12-16 晚，用户定：「牲畜会消耗城市里的食物来保持营养」）──
        /// <summary>营养低于此值时，从所属城市粮仓取 1 单位食物补充（60 &gt; 产仔门槛 50）。</summary>
        private const int FEED_NUTRITION_THRESHOLD = 60;
        /// <summary>城市食物总量 ≤ 此值时不再喂牲畜（给人留口粮）。</summary>
        private const int FEED_FOOD_RESERVE = 8;
        /// <summary>可吃的城市食物（按优先级）。</summary>
        private static readonly string[] FoodIds = { "wheat", "bread", "berries", "fish", "meat", "mushrooms" };

        public static void Reset()
        {
            _year = int.MinValue;
            _worldSeed = int.MinValue;
            _hasBaseline = false;
            _nextTerritory = 0f;
            _lastCounts.Clear();
            _logged.Clear();
            _mateSince.Clear();
            SpawnedInitial = Captured = Culled = FoodProduced = Relocated = Migrated = 0;
            Recovered = 0;
            MatePulled = 0;
            HeldInMate = 0;
            Deaths = 0;
            Fed = 0; FoodEaten = 0;
            MateStarts = MatingActs = BabyChecks = Pregnancies = Births = 0;
            ArtBred = 0;
        }

        // ═══════════ 归属 ═══════════

        public static long GetOwnerCityId(Actor pActor)
        {
            if (pActor == null || pActor.data == null) return -1L;

            try
            {
                long v = -1L;
                pActor.data.get(KeyOwnerCity, out v, -1L);
                return v;
            }
            catch { return -1L; }
        }

        public static bool IsLivestock(Actor pActor)
        {
            return GetOwnerCityId(pActor) > 0L;
        }

        public static City GetOwnerCity(Actor pActor)
        {
            try
            {
                long id = GetOwnerCityId(pActor);
                if (id <= 0L) return null;
                if (World.world == null || World.world.cities == null) return null;

                City c = World.world.cities.get(id);
                if (c == null || c.isRekt() || !c.isAlive()) return null;
                return c;
            }
            catch { return null; }
        }

        public static bool IsEligibleSpecies(Actor pActor)
        {
            try
            {
                if (pActor == null || pActor.asset == null) return false;
                string id = pActor.asset.id;
                return !string.IsNullOrEmpty(id) && EligibleSpecies.Contains(id);
            }
            catch { return false; }
        }

        /// <summary>能不能被「捕获」：可畜牧物种、且还不是牲畜。</summary>
        public static bool IsCapturableAnimal(Actor pActor)
        {
            if (pActor == null || pActor.data == null) return false;
            if (!IsEligibleSpecies(pActor)) return false;
            if (IsLivestock(pActor)) return false;
            try { if (!pActor.isAlive()) return false; } catch { return false; }
            return true;
        }

        public static void SetOwner(Actor pActor, City pCity)
        {
            if (pActor == null || pActor.data == null || pCity == null) return;

            try
            {
                pActor.data.set(KeyOwnerCity, pCity.getID());
                string sp = pActor.asset != null ? pActor.asset.id : string.Empty;
                pActor.data.set(KeyOwnerSpecies, sp ?? string.Empty);
            }
            catch { }
        }

        public static void ClearOwner(Actor pActor)
        {
            if (pActor == null || pActor.data == null) return;

            try
            {
                pActor.data.set(KeyOwnerCity, -1L);
                pActor.data.set(KeyOwnerSpecies, string.Empty);
            }
            catch { }
        }

        // ═══════════ 采集 ═══════════

        /// <summary>收集所有牲畜：key = "cityId|species"。</summary>
        private static Dictionary<string, List<Actor>> Collect()
        {
            var result = new Dictionary<string, List<Actor>>();

            try
            {
                if (World.world == null || World.world.units == null) return result;

                List<Actor> units = World.world.units.getSimpleList();
                if (units == null) return result;

                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    if (a == null || a.data == null || a.asset == null) continue;

                    bool alive = false;
                    try { alive = a.isAlive(); } catch { }
                    if (!alive) continue;

                    long cid = GetOwnerCityId(a);
                    if (cid <= 0L) continue;

                    string species = a.asset.id;
                    if (string.IsNullOrEmpty(species) || !EligibleSpecies.Contains(species)) continue;

                    string key = cid + "|" + species;

                    List<Actor> list;
                    if (!result.TryGetValue(key, out list))
                    {
                        list = new List<Actor>();
                        result[key] = list;
                    }
                    list.Add(a);
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Livestock.Collect: " + e.Message);
            }

            return result;
        }

        public static int CountLivestock(Kingdom pKingdom)
        {
            int n = 0;
            try
            {
                var all = Collect();
                foreach (var kv in all)
                {
                    long cid = ParseCityId(kv.Key);
                    City c = GetCity(cid);
                    if (c != null && c.kingdom == pKingdom) n += kv.Value.Count;
                }
            }
            catch { }
            return n;
        }

        public static bool HasAnyLivestock(Kingdom pKingdom)
        {
            return CountLivestock(pKingdom) > 0;
        }

        // ═══════════ 产肉 / 定价 ═══════════

        /// <summary>普通捕猎 1 头该物种可得 meat（未知物种按 5 保守值）。</summary>
        public static int HuntMeat(string pSpecies)
        {
            int v;
            if (!string.IsNullOrEmpty(pSpecies) && HuntMeatBySpecies.TryGetValue(pSpecies, out v)) return v;
            return 5;
        }

        /// <summary>宰杀 1 头 = 5 × 捕猎肉量（用户 2026-12-15 定）。</summary>
        public static int SlaughterMeat(string pSpecies)
        {
            return HuntMeat(pSpecies) * SLAUGHTER_HUNT_MULTIPLIER;
        }

        /// <summary>牲畜定价（gold）= 宰杀产肉量 × 6（用户 2026-12-15 定）。</summary>
        public static int LivestockPrice(string pSpecies)
        {
            return SlaughterMeat(pSpecies) * LIVESTOCK_PRICE_MULTIPLIER;
        }

        // ═══════════ 劫掠用：按城统计 / 转移 ═══════════

        /// <summary>某城市的牲畜数（按归属统计）。</summary>
        public static int CountLivestockForCity(City pCity)
        {
            if (pCity == null) return 0;

            int n = 0;
            try
            {
                long cid = pCity.getID();
                List<Actor> units = World.world.units.getSimpleList();
                if (units == null) return 0;

                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    if (a == null || a.data == null) continue;
                    if (GetOwnerCityId(a) != cid) continue;
                    bool alive = false; try { alive = a.isAlive(); } catch { }
                    if (alive) n++;
                }
            }
            catch { }
            return n;
        }

        /// <summary>把 pFrom 的至多 pMax 头牲畜转给 pTo（劫掠用）。返回实际转移数。</summary>
        public static int TransferLivestock(City pFrom, City pTo, int pMax)
        {
            if (pFrom == null || pTo == null || pMax <= 0) return 0;

            int moved = 0;
            try
            {
                long fromId = pFrom.getID();
                var herd = new List<Actor>();

                List<Actor> units = World.world.units.getSimpleList();
                if (units == null) return 0;

                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    if (a == null || a.data == null) continue;
                    if (GetOwnerCityId(a) != fromId) continue;
                    bool alive = false; try { alive = a.isAlive(); } catch { }
                    if (alive) herd.Add(a);
                }

                if (herd.Count == 0) return 0;

                int take = Math.Min(pMax, herd.Count);
                List<WorldTile> spots = PickTiles(pTo, take);

                for (int i = 0; i < take; i++)
                {
                    Actor a = herd[i];
                    try
                    {
                        SetOwner(a, pTo);
                        if (spots.Count > 0) a.setCurrentTilePosition(spots[i % spots.Count]);
                        moved++;
                    }
                    catch { }
                }
            }
            catch { }
            return moved;
        }

        // ═══════════ 游牧建国：3 对初始牲畜 ═══════════

        /// <summary>
        /// 游牧国家「建立」时（判定为游牧的那一刻）：
        /// 从国家地形里挑一种可畜牧物种，在首都附近生成 3 对（公母各一）初始牲畜。
        /// </summary>
        public static void EnsureInitialHerd(Kingdom pKingdom)
        {
            if (!Enabled || pKingdom == null || pKingdom.data == null) return;

            try
            {
                bool done = false;
                try { pKingdom.data.get(KeyInitDone, out done, false); } catch { }
                if (done) return;

                // 已经有牲畜（比如打猎捕获来的）→ 不重复生成，直接算完成
                if (HasAnyLivestock(pKingdom))
                {
                    try { pKingdom.data.set(KeyInitDone, true); } catch { }
                    return;
                }

                City capital = pKingdom.capital;
                if (capital == null || capital.zones == null || capital.zones.Count == 0)
                {
                    ExtLog.Info($"Livestock: [{pKingdom.name}] 初始牲畜跳过 —— 首都不可用" +
                                $"（capital={(capital == null ? "null" : capital.name)}，" +
                                $"zones={(capital != null && capital.zones != null ? capital.zones.Count : -1)}）");
                    return;
                }

                string species = PickSpecies(pKingdom);
                int spawned = SpawnHerd(capital, species, INIT_PAIRS);

                if (spawned > 0)
                {
                    // 只有成功才标记完成，避免一次失败就永远不再尝试
                    try { pKingdom.data.set(KeyInitDone, true); } catch { }

                    SpawnedInitial += spawned;
                    ExtLog.Info($"Livestock: [{pKingdom.name}] 游牧建国 → 初始牲畜 {spawned} 头 {species}（{INIT_PAIRS} 对，首都 [{capital.name}]）");
                    try { ZongFaZhiExt.Chronicle.Ext1Chronicle.NomadHerdFounded(pKingdom, species, spawned); } catch { }
                }
                else
                {
                    ExtLog.Warn($"Livestock: [{pKingdom.name}] 初始牲畜生成失败（首都无可用格），稍后重试");
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Livestock.EnsureInitialHerd: " + e.Message);
            }
        }

        /// <summary>从国家地形（城市 zone）的生物群系里挑一种可畜牧物种。</summary>
        private static string PickSpecies(Kingdom pKingdom)
        {
            try
            {
                var found = new List<string>();

                List<City> cities = pKingdom.cities;
                if (cities != null)
                {
                    for (int ci = 0; ci < cities.Count; ci++)
                    {
                        City c = cities[ci];
                        if (c == null || c.zones == null) continue;

                        for (int zi = 0; zi < c.zones.Count; zi++)
                        {
                            TileZone z = c.zones[zi];
                            if (z == null || z.tiles == null) continue;

                            WorldTile[] tiles = z.tiles;
                            for (int ti = 0; ti < tiles.Length; ti++)
                            {
                                WorldTile t = tiles[ti];
                                if (t == null) continue;

                                TileTypeBase ty = t.main_type;
                                if (ty == null || ty.liquid || ty.ocean) continue;

                                string biome = ty.biome_id;
                                if (string.IsNullOrEmpty(biome)) continue;

                                string[] sp;
                                if (!BiomeSpecies.TryGetValue(biome, out sp)) continue;

                                for (int k = 0; k < sp.Length; k++)
                                    if (!found.Contains(sp[k])) found.Add(sp[k]);
                            }
                        }
                    }
                }

                if (found.Count == 0) return DefaultSpecies;

                return found[_rng.Next(found.Count)];
            }
            catch { return DefaultSpecies; }
        }

        private static int SpawnHerd(City pCity, string pSpecies, int pPairs)
        {
            int spawned = 0;

            try
            {
                if (World.world == null || World.world.units == null) return 0;

                int want = pPairs * 2;
                // 2026-12-16：初始畜群选「聚在一起」的格（而不是城内外散），方便相遇成 lover
                List<WorldTile> spots = PickClusterTiles(pCity, want, null);
                if (spots.Count == 0) return 0;

                for (int i = 0; i < want; i++)
                {
                    WorldTile tile = spots[i % spots.Count];

                    Actor a = null;
                    try
                    {
                        a = World.world.units.spawnNewUnit(pSpecies, tile, false, false, 0f, null, false, true);
                    }
                    catch { a = null; }

                    if (a == null) continue;

                    try { SetSex(a, i % 2 == 0 ? ActorSex.Male : ActorSex.Female); } catch { }

                    SetOwner(a, pCity);
                    spawned++;
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Livestock.SpawnHerd: " + e.Message);
            }

            return spawned;
        }

        /// <summary>读性别：true = 公（ActorSex.Male）。与 SetSex 同一套反射。</summary>
        private static bool IsMale(Actor pActor)
        {
            try
            {
                if (pActor == null || pActor.data == null) return true;
                PropertyInfo pi = typeof(ActorData).GetProperty("sex",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pi != null)
                {
                    object v = pi.GetValue(pActor.data, null);
                    return v is ActorSex && (ActorSex)v == ActorSex.Male;
                }
                FieldInfo fi = typeof(ActorData).GetField("<sex>k__BackingField",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fi != null)
                {
                    object v = fi.GetValue(pActor.data);
                    return v is ActorSex && (ActorSex)v == ActorSex.Male;
                }
            }
            catch { }
            return true;
        }

        /// <summary>
        /// 捕获成对（2026-12-16 用户定）：捕获一头牲畜后，若同城同物种没有异性，就地补 1 头异性，
        /// 让畜群能配对繁殖（原来捕获的永远是单头 → 永远不增长 → 淘汰产肉 0）。
        /// </summary>
        private static void EnsureMate(City pCity, Actor pCaptured)
        {
            try
            {
                if (pCity == null || pCaptured == null || pCaptured.asset == null) return;
                string species = pCaptured.asset.id;
                if (string.IsNullOrEmpty(species)) return;
                long cityId = 0;
                try { cityId = pCity.getID(); } catch { }
                bool capMale = IsMale(pCaptured);
                bool hasMate = false;

                List<Actor> units = World.world.units.getSimpleList();
                if (units != null)
                {
                    for (int i = 0; i < units.Count; i++)
                    {
                        Actor a = units[i];
                        if (a == null || a == pCaptured || a.data == null || a.asset == null) continue;
                        if (a.asset.id != species) continue;
                        try { if (!a.isAlive()) continue; } catch { continue; }
                        if (GetOwnerCityId(a) != cityId) continue;
                        if (IsMale(a) != capMale) { hasMate = true; break; }
                    }
                }
                if (hasMate) return;

                WorldTile near = null;
                try { near = pCaptured.current_tile; } catch { }
                List<WorldTile> spots = PickClusterTiles(pCity, 1, near);
                if (spots.Count == 0) return;
                Actor mate = null;
                try { mate = World.world.units.spawnNewUnit(species, spots[0], false, false, 0f, null, false, true); } catch { mate = null; }
                if (mate == null) return;
                SetSex(mate, capMale ? ActorSex.Female : ActorSex.Male);
                SetOwner(mate, pCity);
                ExtLog.Info($"Livestock: [{pCity.name}] 捕获配对 → 补 1 头 {(capMale ? "母" : "公")} {species}（成对，可繁殖）");
            }
            catch { }
        }

        /// <summary>设置性别（ActorData.sex 的 setter 不对外公开，走反射）。</summary>
        private static void SetSex(Actor pActor, ActorSex pSex)
        {
            try
            {
                if (pActor == null || pActor.data == null) return;

                PropertyInfo pi = typeof(ActorData).GetProperty("sex",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pi != null && pi.CanWrite)
                {
                    pi.SetValue(pActor.data, pSex, null);
                    return;
                }

                FieldInfo fi = typeof(ActorData).GetField("<sex>k__BackingField",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fi != null) fi.SetValue(pActor.data, pSex);
            }
            catch { }
        }

        /// <summary>
        /// 人工配种（2026-12-16 晚，每年一次）：对「有配偶 + 雌 + 未孕 + 双方 canBreed + 雌 canMakeBabies +
        ///   同城 + 该城同物种 &lt; HERD_SOFT_CAP」的牲畜按 ARTIFICIAL_BREED_CHANCE 直接加 pregnant 状态；
        ///   孕期用原版 getMaturationTimeSeconds()（已被 ×0.25 缩短），生产走原版 StatusLibrary.actionPregnancyFinish。
        ///   与原版交配链并存互斥（已有 pregnant → 跳过；我们设了 pregnant → 原版 canBreed false 不交配）。
        /// </summary>
        private static void TryArtificialBreeding()
        {
            try
            {
                if (World.world == null || World.world.units == null) return;
                List<Actor> units = World.world.units.getSimpleList();
                if (units == null) return;

                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    if (a == null || a.data == null || a.asset == null) continue;
                    if (!IsLivestock(a)) continue;
                    if (IsMale(a)) continue;                      // 只 雌
                    try { if (a.hasStatus("pregnant")) continue; } catch { continue; }
                    try { if (!a.hasLover()) continue; } catch { continue; }
                    Actor lv = a.lover;
                    if (lv == null || lv.data == null || lv.asset == null || lv == a) continue;
                    if (lv.asset.id != a.asset.id) continue;
                    try { if (!lv.isAlive() || lv.isRekt() || a.isRekt() || !a.isAlive()) continue; } catch { continue; }

                    City owner = GetOwnerCity(a);
                    if (owner == null) continue;
                    City lvCity = GetOwnerCity(lv);
                    if (lvCity != owner) continue;                // 同城

                    if (CountSameSpeciesInCity(owner, a.asset.id) >= HERD_SOFT_CAP) continue;

                    bool ok = false;
                    try { ok = a.canBreed() && lv.canBreed() && BabyHelper.canMakeBabies(a); } catch { ok = false; }
                    if (!ok) continue;

                    if (_rng.NextDouble() >= ARTIFICIAL_BREED_CHANCE) continue;

                    float dur = 60f;
                    try { dur = a.getMaturationTimeSeconds(); } catch { }
                    if (dur < 5f) dur = 5f;
                    try { a.addStatusEffect("pregnant", dur, true); } catch { }
                    try { a.addAfterglowStatus(); } catch { }
                    try { lv.addAfterglowStatus(); } catch { }
                    ArtBred++;
                }
            }
            catch { }
        }

        /// <summary>记录牲畜自然死亡（诊断：营养/年龄/是否饥饿），由 LivestockPatch.CheckDeathPrefix 调用。</summary>
        public static void NoteDeath(string pSpecies, string pCity, int pNutrition, int pAge, bool pStarving)
        {
            try
            {
                Deaths++;
                if (Deaths <= 15 || (Deaths % 20) == 0)
                    ExtLog.Info($"LivestockDeath: [{pCity}] {pSpecies} 自然死亡 营养 {pNutrition} 年龄 {pAge} 饥饿 {pStarving}（累计 {Deaths}）");
            }
            catch { }
        }

        // ═══════════ 城市存粮喂养（2026-12-16 晚）═══════════

        /// <summary>
        /// 2026-12-16 晚（用户定）：牲畜会消耗城市里的食物来保持营养 ——
        ///   营养 &lt; 60 且所属城食物总量 &gt; 8 时，从粮仓取 1 单位食物（wheat/bread/berries/fish/meat/mushrooms 中
        ///   有库存的），按该食物 `restore_nutrition` 加营养（至多到上限）。
        ///   每 1 秒最多 1 单位，直到营养 ≥ 60；城粮紧张（≤8）时不喂，仍可靠吃草。
        /// </summary>
        private static void TryFeedFromCity(Actor pActor, City pOwner)
        {
            try
            {
                if (pActor == null || pOwner == null) return;

                int nut = 0, max = 0;
                try { nut = pActor.getNutrition(); max = pActor.getMaxNutrition(); } catch { return; }
                if (max <= 0) max = 100;
                if (nut >= FEED_NUTRITION_THRESHOLD) return;

                int totalFood = 0;
                try { totalFood = pOwner.getTotalFood(); } catch { }
                if (totalFood <= FEED_FOOD_RESERVE) return;

                string fid = null;
                int restore = 0;
                for (int i = 0; i < FoodIds.Length; i++)
                {
                    string id = FoodIds[i];
                    int amt = 0;
                    try { amt = pOwner.getResourcesAmount(id); } catch { }
                    if (amt <= 0) continue;
                    ResourceAsset ra = null;
                    try { if (AssetManager.resources != null) ra = AssetManager.resources.get(id); } catch { }
                    if (ra == null) continue;
                    fid = id;
                    restore = ra.restore_nutrition;
                    break;
                }
                if (fid == null) return;
                if (restore <= 0) restore = 25;

                int newNut = nut + restore;
                if (newNut > max) newNut = max;

                try { pOwner.takeResource(fid, 1); } catch { return; }
                try { pActor.setNutrition(newNut, true); } catch { }
                Fed++;
                FoodEaten++;
            }
            catch { }
        }

        // ═══════════ 配对靠拢（2026-12-16 晚）═══════════

        /// <summary>
        /// 配对保持（2026-12-16 晚）：
        ///   · 交配任务进行中（任一方 isTask(sexual_reproduction_outside)）：两只距离 > MATE_HOLD_DIST 时，
        ///     清掉两只的移动目标并把这只拉到 lover 同 tile → 钉在一起，让「走到 ≤1 → 3 次交配 → 受孕」能走完；
        ///   · 平时：距离 > MATE_NEAR_DIST 时把这只拉到 lover 身边（不清目标），避免配对走散。
        /// 返回是否移动。
        /// </summary>
        private static bool TryPullToLover(Actor pActor, City pOwner)
        {
            try
            {
                if (pActor == null || pOwner == null || pActor.asset == null) return false;
                Actor lv = pActor.lover;
                if (lv == null || lv.data == null || lv == pActor) return false;
                try { if (!lv.isAlive() || lv.isRekt()) return false; } catch { return false; }
                if (lv.asset == null || lv.asset.id != pActor.asset.id) return false;

                WorldTile ta = pActor.current_tile;
                WorldTile tb = lv.current_tile;
                if (ta == null || tb == null) return false;

                // lover 不在本城地盘内 → 不拉（等它被领地规则拉回来）
                bool lvInside = false;
                try { lvInside = tb.zone != null && tb.zone.city == pOwner; } catch { }
                if (!lvInside) return false;

                bool inMate = false;
                try { inMate = pActor.isTask(MateTaskId) || lv.isTask(MateTaskId); } catch { }
                float near = inMate ? MATE_HOLD_DIST : MATE_NEAR_DIST;

                if (Toolbox.DistTile(ta, tb) <= near) return false;

                List<WorldTile> spots = PickClusterTiles(pOwner, 1, tb);
                if (spots.Count == 0) return false;
                if (spots[0] == ta) return false;

                if (inMate)
                {
                    // 交配期：两只都停下（清移动目标），钉在同一格
                    try { lv.clearTileTarget(); lv.beh_tile_target = null; } catch { }
                    try { pActor.clearTileTarget(); pActor.beh_tile_target = null; } catch { }
                    HeldInMate++;
                }

                pActor.setCurrentTilePosition(spots[0]);
                Relocated++;
                MatePulled++;
                return true;
            }
            catch { return false; }
        }

        // ═══════════ 交配死锁恢复（2026-12-16 晚）═══════════

        /// <summary>诊断用：交配任务是否明显异常（lover 无效，或相距 > MATE_STUCK_DIST）。</summary>
        private static bool IsMateTaskStuck(Actor pActor)
        {
            try
            {
                if (pActor == null || !pActor.isTask(MateTaskId)) return false;
                Actor lv = pActor.lover;
                if (lv == null || lv.data == null) return true;
                try { if (lv.isRekt() || !lv.isAlive()) return true; } catch { return true; }
                WorldTile ta = pActor.current_tile;
                WorldTile tb = lv.current_tile;
                if (ta == null || tb == null) return true;
                return Toolbox.DistTile(ta, tb) > MATE_STUCK_DIST;
            }
            catch { return false; }
        }

        /// <summary>
        /// 交配任务卡死恢复：原版交配链（走到 lover ≤1 → 3 次交配 → 受孕）若被打断（走出城被拉回/目标丢失等），
        /// 动物可能一直停在 sexual_reproduction_outside。这里用「持续时间」判：超过 MATE_STUCK_SECONDS 秒
        /// 仍没有走到 lover 身边（距离 > 1.5）或 lover 无效 → 清任务让它重来。
        /// （正常交配链 ~10 秒，20 秒足够走完；距离远但正在走不会被清。）
        /// </summary>
        private static bool TryRecoverMateTask(Actor pActor, float pNow)
        {
            try
            {
                long id = pActor.getID();
                if (!pActor.isTask(MateTaskId))
                {
                    if (_mateSince.Count > 0) _mateSince.Remove(id);
                    return false;
                }
                float since;
                if (!_mateSince.TryGetValue(id, out since))
                {
                    _mateSince[id] = pNow;
                    return false;
                }
                float dur = pNow - since;
                Actor lv = pActor.lover;
                bool bad = lv == null || lv.data == null;
                if (!bad) { try { bad = lv.isRekt() || !lv.isAlive(); } catch { bad = true; } }
                float dist = 999f;
                if (!bad)
                {
                    WorldTile ta = pActor.current_tile;
                    WorldTile tb = lv.current_tile;
                    if (ta == null || tb == null) bad = true;
                    else dist = Toolbox.DistTile(ta, tb);
                }
                if (bad || dur >= MATE_ABSOLUTE_SECONDS || (dur >= MATE_STUCK_SECONDS && dist > 1.5f))
                {
                    try
                    {
                        pActor.clearTasks();
                        pActor.beh_actor_target = null;
                        try { pActor.clearAttackTarget(); } catch { }
                        try { pActor.clearTileTarget(); } catch { }
                        // 2026-12-16 晚：连 lover 的交配状态一起清（避免另一半继续卡在任务里）
                        if (lv != null && lv.data != null)
                        {
                            try { if (lv.isTask(MateTaskId)) lv.clearTasks(); } catch { }
                            try { lv.beh_actor_target = null; } catch { }
                            try { lv.clearAttackTarget(); } catch { }
                            try { lv.clearTileTarget(); } catch { }
                        }
                    }
                    catch { }
                    _mateSince.Remove(id);
                    Recovered++;
                    if (Recovered <= 5 || (Recovered % 20) == 0)
                        ExtLog.Info($"Livestock: [{(pActor.asset != null ? pActor.asset.id : "?")}] 交配任务卡死（{dur:0}s，距 lover {dist:0.0}）→ 已清理重置（累计 {Recovered} 次）");
                    return true;
                }
                return false;
            }
            catch { return false; }
        }

        // ═══════════ 放牧（2026-12-16 晚）═══════════

        /// <summary>当前格是否在城的「放牧圈」内：城内地盘，或与城内地盘相邻的 zone（GRAZE_ZONE_RINGS 圈）。</summary>
        private static bool IsGrazingAllowed(City pOwner, WorldTile pCur)
        {
            try
            {
                if (pOwner == null || pCur == null) return false;
                TileZone z = pCur.zone;
                if (z == null) return false;
                if (z.city == pOwner) return true;
                if (GRAZE_ZONE_RINGS <= 0) return false;
                if (z.neighbours != null)
                {
                    for (int i = 0; i < z.neighbours.Length; i++)
                    {
                        TileZone nz = z.neighbours[i];
                        if (nz != null && nz.city == pOwner) return true;
                    }
                }
                return false;
            }
            catch { return false; }
        }

        // ═══════════ 繁殖辅助（2026-12-16 晚）═══════════

        /// <summary>某城某物种的存活牲畜数（isPlacePrivateForBreeding 判定用）。</summary>
        public static int CountSameSpeciesInCity(City pCity, string pSpecies)
        {
            if (pCity == null || string.IsNullOrEmpty(pSpecies)) return 0;
            int n = 0;
            try
            {
                long cid = pCity.getID();
                List<Actor> units = World.world.units.getSimpleList();
                if (units == null) return 0;
                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    if (a == null || a.data == null || a.asset == null) continue;
                    if (a.asset.id != pSpecies) continue;
                    if (GetOwnerCityId(a) != cid) continue;
                    bool alive = false; try { alive = a.isAlive(); } catch { }
                    if (alive) n++;
                }
            }
            catch { }
            return n;
        }

        /// <summary>找同城同物种的另一个同伴所在格（拉回时靠拢用）；有 lover 时优先 lover 所在格（别把配对拆散）。</summary>
        private static WorldTile FindHerdmateTile(City pOwner, Actor pSelf)
        {
            try
            {
                if (pOwner == null || pSelf == null || pSelf.asset == null) return null;

                // 2026-12-16 晚：优先靠拢 lover（原先拉回任意同伴，会把配对拆散 → 相距几十格）
                Actor lv = pSelf.lover;
                if (lv != null && lv.data != null)
                {
                    bool ok = true;
                    try { ok = lv.isAlive() && !lv.isRekt(); } catch { ok = false; }
                    if (ok && lv.asset != null && lv.asset.id == pSelf.asset.id)
                    {
                        WorldTile lt = null;
                        try { lt = lv.current_tile; } catch { }
                        if (lt != null) return lt;
                    }
                }
                long cid = pOwner.getID();
                string sp = pSelf.asset.id;
                List<Actor> units = World.world.units.getSimpleList();
                if (units == null) return null;
                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    if (a == null || a == pSelf || a.data == null || a.asset == null) continue;
                    if (a.asset.id != sp) continue;
                    if (GetOwnerCityId(a) != cid) continue;
                    bool alive = false; try { alive = a.isAlive(); } catch { }
                    if (!alive) continue;
                    WorldTile t = null;
                    try { t = a.current_tile; } catch { }
                    if (t != null) return t;
                }
            }
            catch { }
            return null;
        }

        // ═══════════ 格点工具 ═══════════

        /// <summary>
        /// 在辖区内选 pCount 个「聚在一起」的陆地格：以 pNear（可用时）或随机格为起点，
        /// 按距离取最近 pCount 格。初始畜群 / 捕获配对用，让牲畜互相靠近、能成 lover。
        /// </summary>
        private static List<WorldTile> PickClusterTiles(City pCity, int pCount, WorldTile pNear)
        {
            var result = new List<WorldTile>();
            try
            {
                if (pCity == null || pCount <= 0) return result;

                List<TileZone> zones = pCity.zones;
                if (zones == null || zones.Count == 0) return result;

                var ground = new List<WorldTile>();
                for (int zi = 0; zi < zones.Count; zi++)
                {
                    TileZone z = zones[zi];
                    if (z == null || z.tiles == null) continue;
                    WorldTile[] tiles = z.tiles;
                    for (int ti = 0; ti < tiles.Length; ti++)
                    {
                        WorldTile t = tiles[ti];
                        if (t == null) continue;
                        TileTypeBase ty = t.Type;
                        if (ty == null || ty.liquid || ty.ocean) continue;
                        ground.Add(t);
                    }
                }
                if (ground.Count == 0) return result;

                WorldTile start = null;
                if (pNear != null)
                {
                    for (int i = 0; i < ground.Count; i++)
                    {
                        if (ground[i] == pNear) { start = pNear; break; }
                    }
                }
                if (start == null) start = ground[_rng.Next(ground.Count)];
                WorldTile anchor = start;

                ground.Sort(delegate(WorldTile a, WorldTile b)
                {
                    int da = Math.Abs(a.x - anchor.x) + Math.Abs(a.y - anchor.y);
                    int db = Math.Abs(b.x - anchor.x) + Math.Abs(b.y - anchor.y);
                    return da.CompareTo(db);
                });

                int take = Math.Min(pCount, ground.Count);
                for (int i = 0; i < take; i++) result.Add(ground[i]);
            }
            catch { }
            return result;
        }

        private static List<WorldTile> PickTiles(City pCity, int pCount)
        {
            var result = new List<WorldTile>();

            try
            {
                List<TileZone> zones = pCity.zones;
                if (zones == null || zones.Count == 0) return result;

                var ground = new List<WorldTile>();

                for (int zi = 0; zi < zones.Count; zi++)
                {
                    TileZone z = zones[zi];
                    if (z == null || z.tiles == null) continue;

                    WorldTile[] tiles = z.tiles;
                    for (int ti = 0; ti < tiles.Length; ti++)
                    {
                        WorldTile t = tiles[ti];
                        if (t == null) continue;

                        TileTypeBase ty = t.Type;
                        if (ty == null || ty.liquid || ty.ocean) continue;

                        ground.Add(t);
                    }
                }

                if (ground.Count == 0) return result;

                int want = Mathf.Min(pCount, ground.Count);
                for (int i = 0; i < want; i++)
                {
                    // 不放回抽样（简单起见：随机取，允许少量重复后去重）
                    int idx = _rng.Next(ground.Count);
                    WorldTile t = ground[idx];
                    if (!result.Contains(t)) result.Add(t);
                    else i--;
                }
            }
            catch { }

            return result;
        }

        // ═══════════ 打猎捕获（25%） ═══════════

        /// <summary>
        /// 野生动物「首次被打死」时的判定：25% 概率改为捕获（不死亡，成为攻击者城市的牲畜）。
        /// 由 LivestockPatch 的 checkDeath Prefix 调用。
        /// 返回 true = 已捕获（应跳过原版死亡流程）。
        /// </summary>
        public static bool TryCapture(Actor pVictim, Actor pKiller)
        {
            if (!Enabled || pVictim == null || pKiller == null) return false;
            if (!IsCapturableAnimal(pVictim)) return false;

            City city = null;
            try { city = pKiller.city; } catch { }
            if (city == null || city.isRekt() || !city.isAlive()) return false;

            double roll = _rng.NextDouble();
            if (roll >= CAPTURE_CHANCE) return false;

            try
            {
                // ① 归属：成为攻击者城市的牲畜
                SetOwner(pVictim, city);

                // 2026-12-16 用户定：捕获成对 —— 同城同物种若没有异性，补 1 头异性（否则捕获的永远是单头、永不繁殖）
                try { EnsureMate(city, pVictim); } catch { }

                // ② 从死亡边缘拉回来
                try
                {
                    int maxHp = pVictim.getMaxHealth();
                    if (maxHp > 0) pVictim.restoreHealth(maxHp);
                }
                catch { }

                try { pVictim.attackedBy = null; } catch { }
                try { pVictim.clearAttackTarget(); } catch { }
                try { pVictim.clearTileTarget(); } catch { }
                try { pVictim.beh_actor_target = null; } catch { }
                try { pVictim.beh_tile_target = null; } catch { }

                // ③ 让猎人放下目标，避免继续追打
                try { pKiller.beh_actor_target = null; } catch { }
                try { pKiller.clearAttackTarget(); } catch { }
                try { pKiller.clearTileTarget(); } catch { }

                Captured++;
                ExtLog.Info($"Livestock: [{pKiller.name}] 打猎捕获 {pVictim.asset.id} → 归入 [{city.name}] 的牲畜（{CAPTURE_CHANCE * 100f:0}%）");
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("Livestock.TryCapture: " + e.Message);
                return false;
            }
        }

        // ═══════════ 每年淘汰 → 食物 ═══════════

        /// <summary>年份变化时调用：每种牲畜数量增加 → 淘汰增加量的一半，产出食物。</summary>
        public static void AnnualTick()
        {
            if (!Enabled) return;

            try
            {
                if (World.world == null || World.world.units == null) return;

                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (year == _year) return;
                _year = year;

                int seed = 0;
                try { seed = MapBox.current_world_seed_id; } catch { }
                if (seed != _worldSeed)
                {
                    _worldSeed = seed;
                    _lastCounts.Clear();
                    _hasBaseline = false;
                }

                var byKey = Collect();
                var counts = new Dictionary<string, int>();
                foreach (var kv in byKey) counts[kv.Key] = kv.Value.Count;

                // 第一次（或换世界后）：只记基线，不淘汰
                if (!_hasBaseline)
                {
                    _hasBaseline = true;
                    _lastCounts.Clear();
                    foreach (var kv in counts) _lastCounts[kv.Key] = kv.Value;
                    return;
                }

                foreach (var kv in byKey)
                {
                    string key = kv.Key;
                    int prev = 0;
                    _lastCounts.TryGetValue(key, out prev);

                    int now = kv.Value.Count;
                    int delta = now - prev;

                    // 2026-12-16 晚修正：出栏只按存栏 8%（不再按「净增一半」——避免把小群/新配对杀成单头）
                    //   并保留至少 2 头种畜（一公一母）；小群 ≤12 头不出栏。
                    int kill = Mathf.FloorToInt(now * STOCK_CULL_RATIO);
                    if (kill > now - 2) kill = now - 2;
                    if (kill <= 0) continue;

                    long cityId = ParseCityId(key);
                    City city = GetCity(cityId);
                    if (city == null) continue;

                    List<Actor> list = kv.Value;
                    int killed = 0;

                    for (int i = 0; i < list.Count && killed < kill; i++)
                    {
                        Actor a = list[i];
                        if (a == null) continue;
                        try
                        {
                            if (!a.isAlive()) continue;
                            a.dieAndDestroy(AttackType.Other);
                            killed++;
                        }
                        catch { }
                    }

                    if (killed <= 0) continue;

                    // 2026-12-15：逐头按物种产肉 = 5 × 捕猎 meat（羊 10、牛 60、水牛 70…）
                    string species = key.Substring(key.IndexOf('|') + 1);
                    int perHead = SlaughterMeat(species);
                    int food = killed * perHead;
                    int added = 0;
                    // 2026-12-18：入仓失败重试（随机仓可能挑到放不下的；多试几次）
                    for (int attempt = 0; attempt < 5 && added <= 0; attempt++)
                    {
                        try { added = city.addResourcesToRandomStockpile("meat", food - added); } catch { }
                        if (added < 0) added = 0;
                        if (added > food) added = food;
                    }

                    Culled += killed;
                    FoodProduced += added;

                    // 基线取「淘汰后的数量」——明年对比的是今年年底的存栏
                    counts[key] = now - killed;

                    ExtLog.Info($"Livestock: [{city.name}] {year} 年 {species} 存栏 {now}（去年 {prev}）→ 按存栏 {STOCK_CULL_RATIO * 100f:0}% 出栏 {killed} 头 × {perHead} meat（5×捕猎 {HuntMeat(species)}），" +
                                $"产粮 {(added > 0 ? added.ToString() : food + "（入仓失败）")}");
                }

                // 2026-12-16 晚：细诊断 —— 定位「有配偶却不怀孕」卡在哪一环
                try
                {
                    int total = 0, lovers = 0, pregnant = 0, babies = 0, hungry = 0;
                    int canBreedN = 0, canMakeN = 0, offLimitN = 0, afterglowN = 0, ageOkN = 0;
                    int mateTaskN = 0, mateStuckN = 0, mateFarN = 0;
                    foreach (var kv in byKey)
                    {
                        total += kv.Value.Count;
                        for (int i = 0; i < kv.Value.Count; i++)
                        {
                            Actor a = kv.Value[i];
                            if (a == null) continue;
                            try { if (a.lover != null) lovers++; } catch { }
                            try { if (a.hasStatus("pregnant")) pregnant++; } catch { }
                            try { if (!a.isAdult()) babies++; } catch { }
                            try { if (!a.haveNutritionForNewBaby()) hungry++; } catch { }
                            try { if (a.canBreed()) canBreedN++; } catch { }
                            try { if (BabyHelper.canMakeBabies(a)) canMakeN++; } catch { }
                            try { if (a.hasReachedOffspringLimit()) offLimitN++; } catch { }
                            try { if (a.hasStatus("afterglow")) afterglowN++; } catch { }
                            try { if (a.isBreedingAge()) ageOkN++; } catch { }
                            try { if (a.isTask(MateTaskId)) { mateTaskN++; if (IsMateTaskStuck(a)) mateStuckN++; } } catch { }
                            try
                            {
                                if (a.lover != null && a.lover.current_tile != null && a.current_tile != null
                                    && Toolbox.DistTile(a.current_tile, a.lover.current_tile) > MATE_NEAR_DIST) mateFarN++;
                            }
                            catch { }
                        }
                    }
                    ExtLog.Info($"LivestockDiag: {year} 年 牲畜 {total} 头 | 有配偶 {lovers} | 可发情(canBreed) {canBreedN} | 可生育(canMake) {canMakeN} | 孩子满 {offLimitN} | 冷却 {afterglowN} | 成年 {ageOkN} | 交配任务 {mateTaskN} | 卡死 {mateStuckN} | 配对远(>{MATE_NEAR_DIST:0}) {mateFarN} | 靠拢累计 {MatePulled}（交配期钉住 {HeldInMate}） | 怀孕 {pregnant} | 幼崽 {babies} | 营养不足 {hungry} | 群数 {byKey.Count} | 城粮喂养 {Fed}（{FoodEaten} 单位） | 繁殖漏斗: 启动 {MateStarts} / 交配 {MatingActs} / 受孕检查 {BabyChecks} / 受孕 {Pregnancies} / 出生 {Births} / 人工配种 {ArtBred}");
                }
                catch { }

                // 记录今年的数量作为明年基线
                _lastCounts.Clear();
                foreach (var kv in counts) _lastCounts[kv.Key] = kv.Value;

                // 2026-12-16 晚：人工配种（每年一次，绕过原版交配链）
                try { TryArtificialBreeding(); } catch { }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Livestock.AnnualTick: " + e.Message);
            }
        }

        // ═══════════ 领地约束 & 城市存续 ═══════════

        /// <summary>周期调用：牲畜不能离开所属城市范围；城市没了就解除归属。</summary>
        public static void Tick()
        {
            if (!Enabled) return;

            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextTerritory) return;
                _nextTerritory = now + TERRITORY_INTERVAL;

                if (World.world == null || World.world.units == null) return;

                // 兜底：游牧国家若还没有初始牲畜，周期性重试（不依赖判定那一刻的时机）
                try
                {
                    if (World.world.kingdoms != null && World.world.kingdoms.list != null)
                    {
                        List<Kingdom> ks = World.world.kingdoms.list;
                        for (int ki = 0; ki < ks.Count; ki++)
                        {
                            Kingdom k = ks[ki];
                            if (k == null || k.data == null) continue;
                            try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }
                            if (!StateKindSystem.IsNomadicLike(k)) continue;

                            bool done = false;
                            try { k.data.get(KeyInitDone, out done, false); } catch { }
                            if (done) continue;

                            EnsureInitialHerd(k);
                        }
                    }
                }
                catch { }

                List<Actor> units = World.world.units.getSimpleList();
                if (units == null) return;

                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    if (a == null || a.data == null || a.asset == null) continue;

                    long cid = GetOwnerCityId(a);
                    if (cid <= 0L) continue;

                    bool alive = false;
                    try { alive = a.isAlive(); } catch { }
                    if (!alive) continue;

                    City owner = GetCity(cid);
                    if (owner == null)
                    {
                        // 所属城市已消失 → 解除归属（放归野生）
                        ClearOwner(a);
                        continue;
                    }

                    // 不在自己城市的地盘里 / 掉进水里 → 拉回城里的陆地
                    WorldTile cur = null;
                    try { cur = a.current_tile; } catch { }
                    bool inside = false;
                    try { inside = cur != null && cur.zone != null && cur.zone.city == owner; } catch { }

                    bool inWater = false;
                    try
                    {
                        TileTypeBase cty = cur != null ? cur.Type : null;
                        inWater = cty != null && (cty.liquid || cty.ocean);
                    }
                    catch { }

                    // 2026-12-16 晚：营养 < 60 时吃城市存粮补营养（用户定）
                    try { TryFeedFromCity(a, owner); } catch { }

                    // 2026-12-16 晚：交配任务死锁恢复 —— 原版交配链（走到 lover≤1 → 3 次交配 → 受孕）若中途被打断
                    //   （饿→找食、出城被拉回等），动物会卡在 sexual_reproduction_outside；该任务默认不可被繁殖取消，
                    //   作为配偶时也会让别人「无法与它交配」→ 配对死锁、出生归零。这里定期清掉明显卡死的。
                    try { if (TryRecoverMateTask(a, now)) continue; } catch { }

                    // 2026-12-16 晚：配对靠拢 —— 与 lover 相距 > MATE_NEAR_DIST 就拉回 lover 身边（每 6 秒）
                    try { if (TryPullToLover(a, owner)) continue; } catch { }

                    if (inside && !inWater) continue;

                    // 2026-12-16 晚：放牧 —— 允许在城外 1 圈（相邻 zone）吃草；只有跑太远才拉回
                    if (!inWater && IsGrazingAllowed(owner, cur)) continue;

                    // 2026-12-16：拉回时优先靠拢同城同物种的同伴（让畜群能相遇成 lover）
                    WorldTile mateTile = FindHerdmateTile(owner, a);
                    List<WorldTile> spots = PickClusterTiles(owner, 1, mateTile);
                    if (spots.Count == 0) continue;

                    try
                    {
                        a.setCurrentTilePosition(spots[0]);
                        Relocated++;
                    }
                    catch { }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Livestock.Tick: " + e.Message);
            }
        }

        // ═══════════ 弃城迁徙 ═══════════

        /// <summary>
        /// 游牧放弃城市时：把该城的牲畜一并迁到目标城市（改名 + 挪到目标城辖区）。
        /// 由 NomadSystem.Abandon 调用。
        /// </summary>
        public static int MigrateFromCity(City pVictim, City pTarget)
        {
            if (!Enabled || pVictim == null || pTarget == null) return 0;

            int moved = 0;

            try
            {
                if (World.world == null || World.world.units == null) return 0;

                List<Actor> units = World.world.units.getSimpleList();
                if (units == null) return 0;

                long victimId = pVictim.getID();
                List<Actor> herd = new List<Actor>();

                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    if (a == null || a.data == null) continue;
                    if (GetOwnerCityId(a) == victimId) herd.Add(a);
                }

                if (herd.Count == 0) return 0;

                List<WorldTile> spots = PickTiles(pTarget, herd.Count);
                if (spots.Count == 0) return 0;

                for (int i = 0; i < herd.Count; i++)
                {
                    Actor a = herd[i];
                    try
                    {
                        SetOwner(a, pTarget);
                        a.setCurrentTilePosition(spots[i % spots.Count]);
                        moved++;
                    }
                    catch { }
                }

                Migrated += moved;
                ExtLog.Info($"Livestock: [{pVictim.name}] 弃城 → {moved} 头牲畜随居民迁入 [{pTarget.name}]");
            }
            catch (Exception e)
            {
                ExtLog.Debug("Livestock.MigrateFromCity: " + e.Message);
            }

            return moved;
        }

        // ═══════════ 小工具 ═══════════

        private static City GetCity(long pId)
        {
            try
            {
                if (pId <= 0L || World.world == null || World.world.cities == null) return null;
                City c = World.world.cities.get(pId);
                if (c == null || c.isRekt() || !c.isAlive()) return null;
                return c;
            }
            catch { return null; }
        }

        private static long ParseCityId(string pKey)
        {
            try
            {
                int idx = pKey.IndexOf('|');
                if (idx <= 0) return -1L;
                long v;
                return long.TryParse(pKey.Substring(0, idx), out v) ? v : -1L;
            }
            catch { return -1L; }
        }

        public static string Stat()
        {
            return $"初始 {SpawnedInitial}，捕获 {Captured}，淘汰 {Culled}，产粮 {FoodProduced}，归位 {Relocated}，迁徙 {Migrated}";
        }
    }
}
