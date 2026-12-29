using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 流寇政权（2026-12-20 用户拍板；「无领土国家」）。
    ///
    /// ═══ 形态 ═══
    ///   · 一类「特殊国家」：civ Kingdom + StateKind.Bandit（手动 kind，永远不参与按城市自动判定）。
    ///   · 常态 0 城（无 TileZone → 地图无领土色块）；可选 1 座「营寨」（StateKind.BanditCamp 城种，
    ///     有寨才有小色块；面积半径 3 格/~32 zone、人口上限 50、无农田/官制/考课）。
    ///   · 成员 = kingdom.units（部众）；首领 = kingdom.king，称「王」（不称帝）。
    ///   · 无庙号/谥号/太庙/凌烟阁/称帝（本文件外的屏蔽见报告；FinalizeDeathTitles 对 bandit 跳过）。
    ///
    /// ═══ 钱粮 ═══
    ///   · 无寨：公库 ext1_bandit_food（人年）；有寨：粮在营寨城内存粮（扎寨时注入，原版吃）。
    ///   · 起事家底：饥民 0.5 人年/人；亡国残部：旧国余粮（2 人年/人）+ 金。
    ///   · 起事当年免粮耗（草创宽限），起事当年必发一次「初掠」。
    ///   · 每年常例「打秋风」+0.5 人年/人；年耗 1.0 人年/人。
    ///   · 欠粮渐进离散：第 1 年 25% → 第 2 年 45% → 第 3 年起 55%。
    ///   · 劫掠（BanditRaid，复用 RaidPatch 的临时敌对）：掠无家可归者入伙、掠粮/金。
    ///   · 招募：每年一次，王为中心 ≤25 格：无家可归 12%；isStarving 25%。单支上限 50。
    ///
    /// ═══ 关系 ═══
    ///   · 不宣战、不接战：Harmony 拦 DiplomacyManager.startWar / DiplomacyHelpers.isWarNeeded（涉及流寇一律否）。
    ///   · 只有被掠过的国才「记仇」（ext1_bandit_grudge）→ IsBanditEnemyPair 让双方临时敌对（RaidPatch 改）。
    ///   · 弃寨 → 清空仇怨（grudge 清空、结束相关战争）。
    ///
    /// ═══ 首领 ═══
    ///   · 王死/被掠/失踪 → 当次 tick 从部众里选「最强者」接位（武力骰 + 斩获×2）；记第 N 任王。
    ///
    /// ═══ 生灭 ═══
    ///   · 起事：饥民/无家暴动（某城 无家+极饿 ≥10 人，同城 3 年冷却，全图每年最多 1 支）；
    ///     亡国残部（5.6 无地之国原本要注销 → 残部 ≥4 时转流寇，由 PatriarchalSystem 调 TryConvertRemnant）。
    ///   · 灭：部众 ≤3 → removeObject（走 KingdomEndPatch 国终）。
    ///   · 部众 >50 → 尝试建国：营寨升格 / 找空地建城 → 转正常国（去贼号、继承切回宗法）。
    ///   · 招安（2026-12-21）：每两年一次；≥15 人的流寇 → 皇帝优先 / 有接触的正常国招安 → 部众入籍招安方一城，
    ///     王率众编为旁路军「{orig}{归义军/招安军/…}」，流寇国除（endCause=Amnesty，国史写招安）。
    /// </summary>
    internal static class BanditSystem
    {
        public static bool Enabled = true;

        // ── kingdom.data 键 ──
        public const string KeySince = "ext1_bandit_since";
        public const string KeyFood = "ext1_bandit_food";
        public const string KeyGold = "ext1_bandit_gold";
        public const string KeyState = "ext1_bandit_state";
        public const string KeyOrig = "ext1_bandit_orig";
        public const string KeySelf = "ext1_bandit_self";
        public const string KeySeq = "ext1_bandit_seq";
        public const string KeyGrudge = "ext1_bandit_grudge";
        public const string KeyAnnals = "ext1_bandit_annals";
        public const string KeyHungry = "ext1_bandit_hungry";
        public const string KeyCamp = "ext1_bandit_camp";
        public const string KeyRaidYear = "ext1_bandit_raid_year";
        // city.data / actor.data
        public const string KeyCityRiseYear = "ext1_bandit_rise_year";
        public const string KeyRaidId = "ext1_bandit_raid_id";

        // ── 数值（D3/D4/D8/D9/D18/D22/D25）──
        public const int MaxMembers = 50;        // 单支上限（超过 → 尝试建国）
        public const int ExtinctAt = 3;          // 人数 ≤3 → 灭
        public const int RecruitRadius = 25;
        public const double P_Homeless = 0.12;
        public const double P_Starving = 0.25;
        public const int RiseThreshold = 10;     // 无家+极饿 ≥ 此数 → 可起事
        public const int RiseCooldownYears = 3;  // 同城冷却
        public const int MinRiseFollowers = 5;
        public const int MaxRiseFollowers = 10;
        public const double HomeFoodPerHead = 0.5;
        public const double BaseFoodPerHead = 0.5;   // 常例打秋风
        public const double FoodPerHead = 1.0;       // 年耗
        public const int CampMinMembers = 8;
        public const int CampMinFood = 30;
        public const double CampChance = 0.20;
        public const int CampMinZoneGround = 32;
        public const int CampMinIsland = 150;
        public const double CampWanderChance = 0.10;
        public const int CampZoneCap = 32;
        public const float CampZoneRadius = 3f;
        public const int CampPopMax = 50;
        public const double RaidChance = 0.80;
        public const int RaidMinMembers = 5;
        public const int RaidMaxParty = 20;
        public const double RaidDurationSeconds = 20.0;
        public const float RaidMaxDist = 400f;   // 2026-12-20 实测：22x20 大图城距常 >70 → 70 时永无目标；放大到 400（按距离扣分）

        // ── 运行态 ──
        private sealed class BanditRaid
        {
            public long id;
            public long banditKingdomId;
            public long targetKingdomId;
            public long targetCityId;
            public long leaderId = -1L;
            public string leaderName = string.Empty;
            public string targetCityName = string.Empty;
            public int year;
            public double startTime;
            public double endTime;
            public int force;
            public int raiderDeaths;
            public int victimWarriorDeaths;
            public int victimCivilianDeaths;
            public int victimHousesDestroyed;
            public bool resolved;
            public readonly HashSet<long> countedDeathIds = new HashSet<long>();
            public readonly HashSet<long> destroyedHouseIds = new HashSet<long>();
        }

        private static readonly Dictionary<long, BanditRaid> _raids = new Dictionary<long, BanditRaid>();
        /// <summary>>50 流寇无地可立 → 欲攻占的城（banditKingdomId → cityId）；劫掠得手即夺城建国。</summary>
        private static readonly Dictionary<long, long> _seizeTargets = new Dictionary<long, long>();
        /// <summary>灭后实录缓存：kingdomId → annals 文本 / 国号（kingdom 注销后《实录》仍可看）。</summary>
        private static readonly Dictionary<long, string> _deadAnnals = new Dictionary<long, string>();
        private static readonly Dictionary<long, string> _deadNames = new Dictionary<long, string>();
        private static long _nextRaidId = 1L;
        private static int _lastYear = int.MinValue;
        private static int _worldSeed = int.MinValue;
        private static float _nextRaidPoll;
        private static int _lastSpawnYear = int.MinValue;
        private static int _lastAmnestyYear = int.MinValue;
        private static bool _patched;

        // 诊断
        public static int Spawned, Converted, RaidsStarted, RaidsDone, Extincted, Founded, CampsFounded, CampsAbandoned, AmnestyCount, AmnestyRefused;

        public static void Reset()
        {
            _raids.Clear();
            _seizeTargets.Clear();
            _deadAnnals.Clear();
            _deadNames.Clear();
            _nextRaidId = 1L;
            _lastYear = int.MinValue;
            _worldSeed = int.MinValue;
            _nextRaidPoll = 0f;
            _lastSpawnYear = int.MinValue;
            _lastAmnestyYear = int.MinValue;
            Spawned = Converted = RaidsStarted = RaidsDone = Extincted = Founded = CampsFounded = CampsAbandoned = AmnestyCount = AmnestyRefused = 0;
        }

        public static string Stat()
        {
            return $"流寇：起事 {Spawned}，残部转化 {Converted}，掠 {RaidsStarted}（成 {RaidsDone}），扎寨 {CampsFounded}/弃寨 {CampsAbandoned}，建国 {Founded}，招安 {AmnestyCount}（拒 {AmnestyRefused}），灭 {Extincted}";
        }

        // ═══════════ 小工具 ═══════════

        private static int CurrentYear() { try { return Date.getCurrentYear(); } catch { return 0; } }
        private static double WorldTime() { try { return World.world.getCurWorldTime(); } catch { return 0.0; } }

        private static Kingdom GetKingdom(long pId)
        {
            try
            {
                if (pId <= 0L || World.world == null || World.world.kingdoms == null) return null;
                Kingdom k = World.world.kingdoms.get(pId);
                if (k == null || k.data == null) return null;
                try { if (k.isRekt() || !k.isAlive()) return null; } catch { return null; }
                return k;
            }
            catch { return null; }
        }

        private static City GetCity(long pId)
        {
            try
            {
                if (pId <= 0L || World.world == null || World.world.cities == null) return null;
                City c = World.world.cities.get(pId);
                if (c == null || c.data == null) return null;
                try { if (c.isRekt() || !c.isAlive()) return null; } catch { return null; }
                return c;
            }
            catch { return null; }
        }

        public static bool IsBandit(Kingdom pKingdom)
        {
            if (pKingdom == null || pKingdom.data == null) return false;
            try { return StateKindSystem.GetKind(pKingdom) == StateKind.Bandit; } catch { return false; }
        }

        private static bool IsAliveCiv(Kingdom k)
        {
            if (k == null || k.data == null) return false;
            try { if (k.isRekt() || !k.isAlive()) return false; } catch { return false; }
            try { return k.isCiv(); } catch { return false; }
        }

        private static int CountMembers(Kingdom k)
        {
            int n = 0;
            try
            {
                if (k == null || k.units == null) return 0;
                for (int i = 0; i < k.units.Count; i++)
                {
                    Actor a = k.units[i];
                    if (a == null || a.data == null || a.asset == null) continue;
                    bool alive = false;
                    try { alive = a.isAlive(); } catch { }
                    if (!alive) continue;
                    if (a.asset.is_boat) continue;
                    n++;
                }
            }
            catch { }
            return n;
        }

        private static int GetFood(Kingdom k) { int v = 0; try { k.data.get(KeyFood, out v, 0); } catch { } return v; }
        private static void SetFood(Kingdom k, int v) { try { k.data.set(KeyFood, v < 0 ? 0 : v); } catch { } }
        private static int GetGold(Kingdom k) { int v = 0; try { k.data.get(KeyGold, out v, 0); } catch { } return v; }
        private static void SetGold(Kingdom k, int v) { try { k.data.set(KeyGold, v < 0 ? 0 : v); } catch { } }
        private static int GetSince(Kingdom k) { int v = 0; try { k.data.get(KeySince, out v, 0); } catch { } return v; }

        private static long GetCampId(Kingdom k) { long v = -1L; try { k.data.get(KeyCamp, out v, -1L); } catch { } return v; }

        private static City GetCamp(Kingdom k)
        {
            long id = GetCampId(k);
            if (id <= 0L) return null;
            City c = GetCity(id);
            if (c == null || c.kingdom != k) { try { k.data.set(KeyCamp, -1L); } catch { } return null; }
            return c;
        }

        private static void AddAnnals(Kingdom k, int year, string text)
        {
            try
            {
                string s = string.Empty;
                try { k.data.get(KeyAnnals, out s, string.Empty); } catch { }
                string line = (year > 0 ? Chinese_Name.debug.ChronicleEvents.YearText(year) + "，" : string.Empty) + text;
                if (!string.IsNullOrEmpty(s)) s += "\n";
                s += line;
                k.data.set(KeyAnnals, s);
            }
            catch { }
            try { ExtLog.Info("Bandit: [" + (k.name ?? "?") + "] " + text); } catch { }
            NoteBanditReignEvent(k, year, text);
        }

        /// <summary>2026-12-20：流寇纪事（起事/来投/乏食/扎寨/劫掠/被讨伐/建国/灭）同时写入当前流寇王的 ReignEvent
        /// → 进「本纪」（实录）与 国史编年。这样流寇的记录里有扎寨、劫掠、被讨伐等事。</summary>
        private static void NoteBanditReignEvent(Kingdom k, int year, string pText)
        {
            try
            {
                if (k == null || k.data == null || year <= 0 || string.IsNullOrEmpty(pText)) return;
                Chinese_Name.debug.KingdomLedger led;
                if (!Chinese_Name.debug.LineageLedger.TryGet(k.getID(), out led) || led == null || led.records == null || led.records.Count == 0) return;
                Chinese_Name.debug.ReignRecord rec = led.records[led.records.Count - 1];
                if (rec == null) return;
                if (rec.events == null) rec.events = new List<Chinese_Name.debug.ReignEvent>();
                string kind = "law";
                if (pText.Contains("掠") || pText.Contains("围剿") || pText.Contains("灭")) kind = "war";
                else if (pText.Contains("扎寨") || pText.Contains("营")) kind = "build";
                else if (pText.Contains("来投")) kind = "people";
                else if (pText.Contains("乏食")) kind = "disaster";
                rec.events.Add(new Chinese_Name.debug.ReignEvent(year, kind, pText));
            }
            catch { }
        }

        // ── 仇怨 ──

        private static HashSet<long> ParseGrudge(Kingdom k)
        {
            HashSet<long> set = new HashSet<long>();
            try
            {
                string raw = string.Empty;
                k.data.get(KeyGrudge, out raw, string.Empty);
                if (string.IsNullOrEmpty(raw)) return set;
                string[] parts = raw.Split(',');
                for (int i = 0; i < parts.Length; i++)
                {
                    long id;
                    if (long.TryParse(parts[i].Trim(), out id) && id > 0L) set.Add(id);
                }
            }
            catch { }
            return set;
        }

        private static void SaveGrudge(Kingdom k, HashSet<long> set)
        {
            try
            {
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                foreach (long id in set) { if (sb.Length > 0) sb.Append(','); sb.Append(id); }
                k.data.set(KeyGrudge, sb.ToString());
            }
            catch { }
        }

        private static void AddGrudge(Kingdom band, long pOtherKingdomId)
        {
            if (band == null || pOtherKingdomId <= 0L) return;
            HashSet<long> set = ParseGrudge(band);
            if (set.Add(pOtherKingdomId)) SaveGrudge(band, set);
        }

        private static bool IsGrudged(Kingdom band, long pOtherKingdomId)
        {
            try { return pOtherKingdomId > 0L && ParseGrudge(band).Contains(pOtherKingdomId); } catch { return false; }
        }

        private static void ClearGrudge(Kingdom band)
        {
            if (band == null) return;
            try { band.data.set(KeyGrudge, string.Empty); } catch { }
            try
            {
                List<War> ws = new List<War>(band.getWars());
                for (int i = 0; i < ws.Count; i++)
                {
                    War w = ws[i];
                    if (w == null) continue;
                    try { w.removeFromWar(band, false); } catch { }
                }
            }
            catch { }
        }

        // ═══════════ 安装（拦宣战）═══════════

        public static void Install(Harmony pHarmony)
        {
            if (_patched) return;
            _patched = true;

            try
            {
                MethodInfo m = typeof(DiplomacyManager).GetMethod("startWar",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(BanditSystem), nameof(StartWarPrefix)));
                    ExtLog.Info("Bandit: 已挂 DiplomacyManager.startWar（涉及流寇的宣战一律拦下：不劫掠不会开战）");
                }
                else ExtLog.Warn("Bandit: 未找到 DiplomacyManager.startWar");
            }
            catch (Exception e) { ExtLog.Warn("Bandit: startWar 挂载失败 " + e.Message); }

            try
            {
                MethodInfo m = typeof(DiplomacyHelpers).GetMethod("isWarNeeded",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(BanditSystem), nameof(IsWarNeededPrefix)));
                    ExtLog.Info("Bandit: 已挂 DiplomacyHelpers.isWarNeeded（流寇不主动宣战）");
                }
            }
            catch (Exception e) { ExtLog.Warn("Bandit: isWarNeeded 挂载失败 " + e.Message); }

            // 2026-12-21：弹道 kingdom 为空/已注销 → ProjectileManager.checkCollision 的 `projectile.kingdom.asset...` NRE。
            //   前缀先摘掉这些失效弹道（不改原版逻辑；正常弹道不动）。
            try
            {
                Type pm = ZongFaZhiExt.Farms.FarmSystem.FindGameType("ProjectileManager");
                MethodInfo m = pm != null ? pm.GetMethod("checkCollision", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(BanditSystem), nameof(ProjectileCollisionGuardPrefix)));
                    ExtLog.Info("Bandit: 已挂 ProjectileManager.checkCollision（弹道 kingdom 为空/已注销 → 移除该弹道，防 NRE）");
                }
                else ExtLog.Warn("Bandit: 未找到 ProjectileManager.checkCollision");
            }
            catch (Exception e) { ExtLog.Warn("Bandit: checkCollision 挂载失败 " + e.Message); }

            // ★ 2026-12-20 21:30 局报错修：已注销王国（asset==null）残留引用（Projectile.kingdom / EnemiesFinder 缓存）
            //   → EnemiesFinder.findEnemiesFrom → EnemyFinderContainer.getData 的 `_kingdom.asset` NRE ×599。
            //   兜底：kingdom 已失（null / asset==null / data==null）→ 直接返回空 EnemyFinderData（不再查缓存容器）。
            try
            {
                Type ef = ZongFaZhiExt.Farms.FarmSystem.FindGameType("EnemiesFinder");
                MethodInfo m = ef != null ? ef.GetMethod("findEnemiesFrom",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) : null;
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(BanditSystem), nameof(FindEnemiesPrefix)));
                    ExtLog.Info("Bandit: 已挂 EnemiesFinder.findEnemiesFrom（流寇灭后残留弹道：已注销王国 → 空敌表，防 NRE）");
                }
                else ExtLog.Warn("Bandit: 未找到 EnemiesFinder.findEnemiesFrom");
            }
            catch (Exception e) { ExtLog.Warn("Bandit: findEnemiesFrom 挂载失败 " + e.Message); }

            // ★ 2026-12-20 实测修：流寇部众「无城」会被原版 check_join_city / check_join_empty_nearby_city 决策拉回附近城市
            //   （BehJoinCity / BehFindNearbyPotentialCivCityToJoin → removeFromPreviousFaction + joinCity(别国城) → 退国），
            //   或被 build_civ_city_here / try_to_start_new_civilization 自己建国 → 部众秒散。
            //   这里把这些行为 + Actor.joinCity 对外国城的路径一律拦住（回自己的营寨/离城(null)仍放行）。
            try
            {
                PatchBeh(pHarmony, "ai.behaviours.BehJoinCity", "execute", "Bandit: 已挂 BehJoinCity（流寇部众不投别城）");
                PatchBeh(pHarmony, "ai.behaviours.BehFindNearbyPotentialCivCityToJoin", "execute", "Bandit: 已挂 BehFindNearbyPotentialCivCityToJoin（流寇部众不投别城）");
                PatchBeh(pHarmony, "ai.behaviours.BehCheckBuildCity", "execute", "Bandit: 已挂 BehCheckBuildCity（流寇部众不自建城）");
                PatchBeh(pHarmony, "BehCheckStartCivilization", "execute", "Bandit: 已挂 BehCheckStartCivilization（流寇部众不自立国）");
            }
            catch (Exception e) { ExtLog.Warn("Bandit: 行为屏蔽挂载失败 " + e.Message); }

            try
            {
                MethodInfo m = typeof(Actor).GetMethod("joinCity",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(City) }, null);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(BanditSystem), nameof(JoinCityPrefix)));
                    ExtLog.Info("Bandit: 已挂 Actor.joinCity（流寇部众不得入非流寇城；回营寨/离城放行）");
                }
            }
            catch (Exception e) { ExtLog.Warn("Bandit: joinCity 挂载失败 " + e.Message); }

            // 营寨城种上限：面积（半径 3 格 / 32 zone）、扩张半径 4、人口上限 50 —— 仿 Stronghold 的挂法，只认 StateKind.BanditCamp
            try
            {
                MethodInfo m = typeof(City).GetMethod("addZone",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(BanditSystem), nameof(CampAddZonePrefix)));
                    ExtLog.Info("Bandit: 已挂 City.addZone（营寨面积上限：半径 " + CampZoneRadius + " 格 / " + CampZoneCap + " zone）");
                }
            }
            catch (Exception e) { ExtLog.Warn("Bandit: addZone 挂载失败 " + e.Message); }

            try
            {
                MethodInfo m = typeof(City).GetMethod("getZoneRange",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(BanditSystem), nameof(CampZoneRangePostfix)));
            }
            catch (Exception e) { ExtLog.Warn("Bandit: getZoneRange 挂载失败 " + e.Message); }

            try
            {
                MethodInfo m = typeof(City).GetMethod("getPopulationMaximum",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null)
                {
                    pHarmony.Patch(m, postfix: new HarmonyMethod(typeof(BanditSystem), nameof(CampPopMaxPostfix)));
                    ExtLog.Info("Bandit: 已挂 City.getPopulationMaximum（营寨人口上限 " + CampPopMax + "）");
                }
            }
            catch (Exception e) { ExtLog.Warn("Bandit: getPopulationMaximum 挂载失败 " + e.Message); }

            ExtLog.Info("Bandit: 流寇政权系统就绪（无城流寇/营寨/劫掠/强者继承/≤3 灭/>50 建国）");
        }

        // ═══════════ 已注销王国残留引用防护（EnemiesFinder）═══════════

        /// <summary>2026-12-21：弹道 kingdom 为空 / 已注销（asset==null）→ 从弹道表摘掉，避免 checkCollision 里 `projectile.kingdom.asset` NRE。</summary>
        private static bool ProjectileCollisionGuardPrefix(ProjectileManager __instance)
        {
            try
            {
                if (!Enabled || __instance == null) return true;
                List<Projectile> list = __instance.list;
                if (list == null || list.Count < 2) return true;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    Projectile pr = list[i];
                    if (pr == null) continue;
                    Kingdom pk = null;
                    try { pk = pr.kingdom; } catch { }
                    if (pk == null || pk.asset == null || pk.data == null)
                    {
                        try { list.RemoveAt(i); } catch { }
                    }
                }
            }
            catch { }
            return true;
        }

        private static bool FindEnemiesPrefix(WorldTile pTile, Kingdom pKingdom, int pChunkRange, ref EnemyFinderData __result)
        {
            try
            {
                if (!Enabled) return true;
                if (pKingdom == null || pKingdom.asset == null || pKingdom.data == null)
                {
                    __result = new EnemyFinderData();   // 空敌表（list 为空）
                    return false;
                }
            }
            catch { }
            return true;
        }

        // ═══════════ 行为屏蔽（流寇部众不投别城、不自建城）═══════════

        private static void PatchBeh(Harmony pHarmony, string pTypeName, string pMethod, string pLog)
        {
            try
            {
                Type t = null;
                try { t = ZongFaZhiExt.Farms.FarmSystem.FindGameType(pTypeName); } catch { }
                if (t == null)
                {
                    ExtLog.Warn("Bandit: 找不到行为类型 " + pTypeName);
                    return;
                }
                MethodInfo m = t.GetMethod(pMethod, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m == null) { ExtLog.Warn("Bandit: 找不到 " + pTypeName + "." + pMethod); return; }
                pHarmony.Patch(m, prefix: new HarmonyMethod(typeof(BanditSystem), nameof(BlockBanditBehPrefix)));
                ExtLog.Info(pLog);
            }
            catch (Exception e) { ExtLog.Warn("Bandit: PatchBeh " + pTypeName + " 失败 " + e.Message); }
        }

        /// <summary>流寇部众的「投城/建城」行为：直接 Stop（不再往下走 removeFromPreviousFaction/joinCity）。</summary>
        private static bool BlockBanditBehPrefix(Actor pActor, ref ai.behaviours.BehResult __result)
        {
            try
            {
                if (!Enabled || pActor == null) return true;
                Kingdom ak = null;
                try { ak = pActor.kingdom; } catch { }
                if (ak != null && IsBandit(ak))
                {
                    __result = ai.behaviours.BehResult.Stop;
                    return false;
                }
            }
            catch { }
            return true;
        }

        /// <summary>流寇部众 joinCity：只能回「本流寇国的营寨」或 joinCity(null)；不得入外国城。</summary>
        private static bool JoinCityPrefix(Actor __instance, City pCity)
        {
            try
            {
                if (!Enabled || __instance == null || pCity == null) return true;
                Kingdom ak = null;
                try { ak = __instance.kingdom; } catch { }
                if (ak == null || !IsBandit(ak)) return true;
                Kingdom pk = null;
                try { pk = pCity.kingdom; } catch { }
                if (pk == ak) return true;      // 自己的营寨
                return false;                   // 别国城：拦
            }
            catch { return true; }
        }

        /// <summary>从公库粮里「喂」部众：nutrition 补满（无城无粮仓 → 必须由公库账来喂，否则他们饿死）。
        /// 只在「本年粮够（不欠粮）」时调用；欠粮年不喂（配合欠粮离散 + 原版饿死）。</summary>
        private static void FeedMembers(Kingdom k)
        {
            try
            {
                if (k == null || k.units == null) return;
                for (int i = 0; i < k.units.Count; i++)
                {
                    Actor a = k.units[i];
                    if (a == null || a.data == null || a.asset == null) continue;
                    try
                    {
                        if (!a.isAlive() || a.asset.is_boat) continue;
                        int mx = a.getMaxNutrition();
                        if (mx > 0 && a.getNutrition() < mx) a.setNutrition(mx, true);
                    }
                    catch { }
                }
            }
            catch { }
        }

        // ═══════════ 营寨城种：面积/人口上限（仿 Stronghold，只认 BanditCamp）═══════════

        private static bool CampAddZonePrefix(City __instance, TileZone __0)
        {
            if (!Enabled || __instance == null || __0 == null) return true;
            try
            {
                if (StateKindSystem.GetCityKind(__instance) != StateKind.BanditCamp) return true;

                int count = 0;
                try { count = __instance.countZones(); } catch { }
                if (count >= CampZoneCap) return false;

                TileZone center = null;
                try
                {
                    WorldTile t = __instance.getTile(false);
                    if (t != null) center = t.zone;
                }
                catch { }
                if (center == null)
                {
                    try { List<TileZone> zs = __instance.zones; if (zs != null && zs.Count > 0) center = zs[0]; } catch { }
                }
                if (center != null)
                {
                    int dx = __0.x - center.x;
                    int dy = __0.y - center.y;
                    if (dx * dx + dy * dy > CampZoneRadius * CampZoneRadius) return false;
                }
            }
            catch { }
            return true;
        }

        private static void CampZoneRangePostfix(City __instance, ref int __result)
        {
            try
            {
                if (!Enabled || __instance == null) return;
                if (StateKindSystem.GetCityKind(__instance) != StateKind.BanditCamp) return;
                if (__result > 4) __result = 4;
            }
            catch { }
        }

        private static void CampPopMaxPostfix(City __instance, ref int __result)
        {
            try
            {
                if (!Enabled || __instance == null) return;
                if (StateKindSystem.GetCityKind(__instance) != StateKind.BanditCamp) return;
                if (__result > CampPopMax) __result = CampPopMax;
            }
            catch { }
        }

        private static bool StartWarPrefix(Kingdom pAttacker, Kingdom pDefender, ref War __result)
        {
            try
            {
                if (!Enabled) return true;
                if (IsBandit(pAttacker) || IsBandit(pDefender))
                {
                    __result = null;
                    return false;
                }
            }
            catch { }
            return true;
        }

        private static bool IsWarNeededPrefix(Kingdom pKingdom, ref bool __result)
        {
            try
            {
                if (!Enabled) return true;
                if (IsBandit(pKingdom)) { __result = false; return false; }
            }
            catch { }
            return true;
        }

        // ═══════════ 年度推进 ═══════════

        /// <summary>每帧调用（GeoRegionMapPainter.TickInner）：年度一次 + 劫掠超时轮询。</summary>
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
                    _lastYear = int.MinValue;
                    _raids.Clear();
                    _lastSpawnYear = int.MinValue;
                    _lastAmnestyYear = int.MinValue;
                }

                int year = CurrentYear();
                if (year != _lastYear)
                {
                    _lastYear = year;
                    YearTick(year);
                }

                RaidPoll();
            }
            catch (Exception e)
            {
                ExtLog.Debug("Bandit.Tick: " + e.Message);
            }
        }

        private static void YearTick(int year)
        {
            try { TrySpawnFromFamine(year); } catch (Exception e) { ExtLog.Debug("Bandit.Spawn: " + e.Message); }

            List<Kingdom> list = World.world.kingdoms.list;
            if (list == null) return;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                Kingdom k = list[i];
                if (k == null || k.data == null) continue;
                try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }
                if (!IsBandit(k)) continue;
                try { TickBandit(k, year); } catch (Exception e) { ExtLog.Debug("Bandit.TickBandit: " + e.Message); }
            }
            try { SweepBanditLedgerLabels(year); } catch { }
            // 2026-12-21 招安：每两年一次（建国判定在 TickBandit 里已先跑 → 建国优先；已建国的 IsBandit=false 不再被招安）
            try { TryAmnestyPass(year); } catch (Exception e) { ExtLog.Debug("Bandit.Amnesty: " + e.Message); }
        }

        private static void TickBandit(Kingdom k, int year)
        {
            int members = CountMembers(k);
            if (members <= ExtinctAt) { Extinct(k, year, "众散"); return; }

            EnsureKing(k, year);
            Recruit(k, year);

            FoodTick(k, year);
            if (CountMembers(k) <= ExtinctAt) { Extinct(k, year, "乏食"); return; }

            TryCamp(k, year);
            if (CountMembers(k) <= ExtinctAt) { Extinct(k, year, "众散"); return; }

            if (CountMembers(k) > MaxMembers) TryFoundState(k, year);

            TryRaid(k, year);
        }

        // ═══════════ 起事：饥民/无家暴动 ═══════════

        private static void TrySpawnFromFamine(int year)
        {
            if (_lastSpawnYear == year) return;   // 全图每年最多 1 支

            List<Kingdom> ks = World.world.kingdoms.list;
            if (ks == null) return;

            City bestCity = null;
            Kingdom bestK = null;
            int bestCnt = 0;

            for (int i = 0; i < ks.Count; i++)
            {
                Kingdom k = ks[i];
                if (!IsAliveCiv(k) || IsBandit(k)) continue;
                List<City> cs = k.cities;
                if (cs == null) continue;
                for (int ci = 0; ci < cs.Count; ci++)
                {
                    City c = cs[ci];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive()) continue; } catch { continue; }
                    int lastRise = 0;
                    try { c.data.get(KeyCityRiseYear, out lastRise, 0); } catch { }
                    if (year - lastRise < RiseCooldownYears) continue;

                    int cnt = 0;
                    foreach (Actor a in c.getUnits())
                    {
                        if (a == null || a.data == null || a.asset == null) continue;
                        try { if (!a.isAlive() || a.asset.is_boat || a.isBaby()) continue; } catch { continue; }
                        try { if (a.isKing() || a.isCityLeader()) continue; } catch { }
                        if (IsProtectedArmyMember(a)) continue;   // 2026-12-22：旁路/中央军成员（有军籍）不被流寇起事卷走
                        bool desperate = false;
                        try { desperate = !a.hasHouse() || a.isStarving(); } catch { }
                        if (desperate) cnt++;
                    }
                    if (cnt > bestCnt) { bestCnt = cnt; bestCity = c; bestK = k; }
                }
            }

            if (bestCity == null || bestCnt < RiseThreshold) return;

            List<Actor> pool = CollectDesperate(bestCity);
            if (pool.Count < MinRiseFollowers) return;

            Actor leader = PickStrongestFrom(pool);
            if (leader == null) return;

            // 取从众（含头目）5–10 人
            int want = Math.Min(pool.Count, UnityEngine.Random.Range(MinRiseFollowers, MaxRiseFollowers + 1));
            List<Actor> chosen = new List<Actor>();
            chosen.Add(leader);
            for (int i = 0; i < pool.Count && chosen.Count < want; i++)
            {
                Actor a = pool[i];
                if (a == null || a == leader) continue;
                chosen.Add(a);
            }

            Kingdom nk = null;
            try { nk = World.world.kingdoms.makeNewCivKingdom(leader); }
            catch (Exception e) { ExtLog.Debug("Bandit.Spawn makeKingdom: " + e.Message); }
            if (nk == null) return;

            for (int i = 0; i < chosen.Count; i++)
            {
                Actor a = chosen[i];
                if (a == null) continue;
                try { a.joinCity(null); } catch { }
                try { if (a.kingdom != nk) a.joinKingdom(nk); } catch { }
            }

            string orig = SafeCityName(bestCity);
            string self = RandomSelfName();
            string nm = ComposeName(nk, orig, self);
            try { nk.setName(nm, true); } catch { }

            nk.data.set(KeySince, year);
            nk.data.set(KeyFood, (int)Math.Ceiling(chosen.Count * HomeFoodPerHead));
            nk.data.set(KeyGold, 0);
            nk.data.set(KeyOrig, orig);
            nk.data.set(KeySelf, self);
            nk.data.set(KeySeq, 1);
            nk.data.set(KeyGrudge, string.Empty);
            nk.data.set(KeyHungry, 0);
            nk.data.set(KeyCamp, -1L);
            nk.data.set(KeyState, 0);

            StateKindSystem.SetKind(nk, StateKind.Bandit);
            // 2026-12-20：流寇在账本里的「朝」改写成流寇本身（无氏/无朝号）→ 天下年表条形图不再出「X氏X国」
            RelabelBanditLedger(nk, nk.name, year, year, true);
            try { bestCity.data.set(KeyCityRiseYear, year); } catch { }

            _lastSpawnYear = year;
            Spawned++;
            AddAnnals(nk, year, leader.name + "以饥民起于" + orig + "，众" + chosen.Count + "人。");
            ExtLog.Info("Bandit: 起事 —— [" + nk.name + "] " + leader.name + " 率 " + chosen.Count + " 人（" + orig + " 无家/饥民 " + bestCnt + " 人）");
            // 2026-12-22 列传：聚众起事 → 落草为寇（记在原属国名下）
            try
            {
                Kingdom prevK = null; try { prevK = bestCity != null ? bestCity.kingdom : null; } catch { }
                if (prevK != null && prevK.data != null && prevK != nk)
                {
                    for (int i = 0; i < chosen.Count; i++)
                    {
                        Actor a = chosen[i];
                        if (a == null || a.data == null) continue;
                        string txt = ReferenceEquals(a, leader)
                            ? "聚众起事，落草为寇（" + (nk.name ?? "?") + "）"
                            : "随" + (leader.name ?? "?") + "起事，落草为寇（" + (nk.name ?? "?") + "）";
                        ZongFaZhiExt.Chronicle.Ext1Chronicle.RecordDeed(a.data.id, a.name ?? "?", prevK, bestCity, "bandit", txt);
                    }
                }
            }
            catch { }
        }

        private static List<Actor> CollectDesperate(City c)
        {
            List<Actor> list = new List<Actor>();
            try
            {
                foreach (Actor a in c.getUnits())
                {
                    if (a == null || a.data == null || a.asset == null) continue;
                    try { if (!a.isAlive() || a.asset.is_boat || a.isBaby()) continue; } catch { continue; }
                    try { if (a.isKing() || a.isCityLeader()) continue; } catch { }
                    if (IsProtectedArmyMember(a)) continue;   // 2026-12-22：旁路/中央军成员不被流寇卷走
                    bool desperate = false;
                    try { desperate = !a.hasHouse() || a.isStarving(); } catch { }
                    if (desperate) list.Add(a);
                }
            }
            catch { }
            return list;
        }

        private static string SafeCityName(City c)
        {
            string n = string.Empty;
            try { n = c.name ?? string.Empty; } catch { }
            n = StripCitySuffix(n);
            if (n.Length == 0) n = "流民";
            return n;
        }

        private static string StripCitySuffix(string pName)
        {
            string n = pName == null ? string.Empty : pName.Trim();
            if (n.EndsWith("据点", StringComparison.Ordinal) && n.Length > 2) n = n.Substring(0, n.Length - 2);
            return n;
        }

        // ═══════════ 亡国残部转化 ═══════════

        /// <summary>
        /// 宪法 5.6 无地之国注销前调用：若残部 ≥4 → 改为流寇（同一 Kingdom 对象，换 StateKind.Bandit）。
        /// 返回 true = 已转化（调用方别再注销它）。
        /// </summary>
        public static bool TryConvertRemnant(Kingdom pKingdom, int pYear)
        {
            if (!Enabled || pKingdom == null || pKingdom.data == null) return false;
            if (IsBandit(pKingdom)) return false;
            if (!IsAliveCiv(pKingdom)) return false;

            int n = CountMembers(pKingdom);
            if (n <= ExtinctAt) return false;   // 残部不足 4 人 → 照旧散

            Actor best = PickStrongest(pKingdom);
            if (best == null) return false;

            string orig = string.Empty;
            try
            {
                FieldInfo f = pKingdom.data.GetType().GetField("last_capital_id");
                if (f != null)
                {
                    long cid = 0L;
                    try { cid = Convert.ToInt64(f.GetValue(pKingdom.data)); } catch { }
                    if (cid > 0L)
                    {
                        City c = GetCity(cid);
                        if (c != null) orig = StripCitySuffix(c.name);
                    }
                }
            }
            catch { }
            if (orig.Length == 0)
            {
                string kn = (pKingdom.name ?? string.Empty).Trim();
                if (kn.EndsWith("国", StringComparison.Ordinal) && kn.Length > 1) kn = kn.Substring(0, kn.Length - 1);
                orig = kn.Length > 0 ? kn : "流民";
            }

            string self = RandomSelfName();
            string nm = ComposeName(pKingdom, orig, self);
            try { pKingdom.setName(nm, true); } catch { }

            pKingdom.data.set(KeySince, pYear);
            pKingdom.data.set(KeyFood, n * 2);
            pKingdom.data.set(KeyGold, n * 2);
            pKingdom.data.set(KeyOrig, orig);
            pKingdom.data.set(KeySelf, self);
            pKingdom.data.set(KeySeq, 1);
            pKingdom.data.set(KeyGrudge, string.Empty);
            pKingdom.data.set(KeyHungry, 0);
            pKingdom.data.set(KeyCamp, -1L);
            pKingdom.data.set(KeyState, 0);

            StateKindSystem.SetKind(pKingdom, StateKind.Bandit);
            RelabelBanditLedger(pKingdom, pKingdom.name, pYear, pYear);

            try
            {
                bool hasKing = pKingdom.hasKing() && pKingdom.king != null && pKingdom.king.isAlive();
                if (!hasKing) SetBanditKing(pKingdom, best);
            }
            catch { }

            Converted++;
            AddAnnals(pKingdom, pYear, "故" + orig + "残部" + n + "人，推" + best.name + "为首，流徙为寇。");
            return true;
        }

        // ═══════════ 王位（强者继承）═══════════

        /// <summary>对外：王位空时立刻按「最强者」补位（KingdomSuccessionPatch 拦下宗法继承内核后调用）。</summary>
        public static void EnsureKingNow(Kingdom k)
        {
            try { if (k != null && k.data != null && IsBandit(k)) EnsureKing(k, CurrentYear()); } catch { }
        }

        /// <summary>2026-12-20：流寇强者继承 = 同朝继位（LawfulAccession，不换朝）；清掉内核残留的改朝标记，
        /// 让 LineageLedger 的 RecordAccession 记成同一朝的新一任（fromId 接前任），不产生「改朝」。</summary>
        private static void SetBanditKing(Kingdom k, Actor pBest)
        {
            bool keepKind = false;
            try { keepKind = !string.IsNullOrEmpty(Chinese_Name.debug.LineageLedger.CurrentAccessionKind); } catch { }
            try
            {
                if (!keepKind)
                {
                    Chinese_Name.debug.LineageLedger.CurrentAccessionKind = "LawfulAccession";
                    Chinese_Name.debug.LineageLedger.CurrentFoundingCause = string.Empty;
                }
                k.setKing(pBest);
            }
            finally
            {
                if (!keepKind)
                {
                    try { Chinese_Name.debug.LineageLedger.CurrentAccessionKind = string.Empty; Chinese_Name.debug.LineageLedger.CurrentFoundingCause = string.Empty; } catch { }
                }
            }
        }

        private static void EnsureKing(Kingdom k, int year)
        {
            Actor cur = null;
            try { cur = k.king; } catch { }
            if (cur != null && cur.data != null)
            {
                bool alive = false;
                try { alive = cur.isAlive(); } catch { }
                if (alive) return;
            }

            Actor best = PickStrongest(k);
            if (best == null) return;

            int seq = 0;
            try { k.data.get(KeySeq, out seq, 0); } catch { }
            int next = seq <= 0 ? 1 : seq + 1;
            try { SetBanditKing(k, best); } catch { }
            try { k.data.set(KeySeq, next); } catch { }
            if (next > 1)
                AddAnnals(k, year, "王位虚，众推" + best.name + "为第" + ChronicleCount(next) + "任王。");
        }

        private static string ChronicleCount(int n)
        {
            try { return Chinese_Name.debug.ChronicleEvents.CountText(n); } catch { return n.ToString(); }
        }

        private static Actor PickStrongest(Kingdom k)
        {
            List<Actor> units = new List<Actor>();
            try
            {
                if (k.units != null)
                    for (int i = 0; i < k.units.Count; i++) units.Add(k.units[i]);
            }
            catch { }
            return PickStrongestFrom(units);
        }

        private static Actor PickStrongestFrom(List<Actor> pUnits)
        {
            Actor best = null;
            double bestScore = -1.0;
            if (pUnits == null) return null;
            for (int i = 0; i < pUnits.Count; i++)
            {
                Actor a = pUnits[i];
                if (a == null || a.data == null || a.asset == null) continue;
                try { if (!a.isAlive() || a.asset.is_boat || a.isBaby()) continue; } catch { continue; }
                double dice = 0.0;
                try { dice = ai.ActorTool.attributeDice(a); } catch { }
                double kills = 0.0;
                try { kills = a.data.kills; } catch { }
                double s = dice + kills * 2.0;
                if (s > bestScore) { bestScore = s; best = a; }
            }
            return best;
        }

        // ═══════════ 招募（附近无家/极饿）═══════════

        private static void Recruit(Kingdom k, int year)
        {
            int members = CountMembers(k);
            if (members >= MaxMembers) return;

            Actor king = null;
            try { king = k.king; } catch { }
            WorldTile kt = null;
            if (king != null) { try { kt = king.current_tile; } catch { } }
            if (kt == null) return;

            List<Actor> units = null;
            try { units = World.world.units.getSimpleList(); } catch { }
            if (units == null) return;

            int added = 0;
            int homeless = 0, starving = 0;
            for (int i = 0; i < units.Count; i++)
            {
                if (CountMembers(k) >= MaxMembers) break;
                Actor a = units[i];
                if (a == null || a.data == null || a.asset == null) continue;
                try
                {
                    if (!a.isAlive() || a.asset.is_boat || a.isBaby()) continue;
                }
                catch { continue; }
                Kingdom ak = null;
                try { ak = a.kingdom; } catch { }
                if (ak == null || ak == k) continue;
                if (!IsAliveCiv(ak) || IsBandit(ak)) continue;
                try { if (a.isKing() || a.isCityLeader()) continue; } catch { }
                if (IsProtectedArmyMember(a)) continue;   // 2026-12-22：旁路/中央军成员不被流寇招募

                WorldTile at = null;
                try { at = a.current_tile; } catch { }
                if (at == null) continue;
                int dist = Math.Abs(at.x - kt.x) + Math.Abs(at.y - kt.y);
                if (dist > RecruitRadius) continue;

                bool hom = false, star = false;
                try { hom = !a.hasHouse(); } catch { }
                try { star = a.isStarving(); } catch { }
                if (!hom && !star) continue;

                double p = 0.0;
                if (hom) p = P_Homeless;
                if (star && P_Starving > p) p = P_Starving;
                if (UnityEngine.Random.value >= p) continue;

                if (JoinBandit(a, k, kt))
                {
                    added++;
                    if (hom) homeless++;
                    if (star) starving++;
                }
            }

            if (added > 0)
            {
                AddAnnals(k, year, "附近" + (homeless > 0 ? "无家者" : string.Empty) + (homeless > 0 && starving > 0 ? "、" : string.Empty)
                    + (starving > 0 ? "饥民" : string.Empty) + added + "人来投。");
            }
        }

        private static bool IsProtectedArmyMember(Actor a)
        {
            try { return a != null && a.army != null && ZongFaZhiExt.Armies.AuxArmySystem.IsAux(a.army); }
            catch { return false; }
        }

        private static bool JoinBandit(Actor a, Kingdom band, WorldTile pTile)
        {
            try
            {
                if (IsProtectedArmyMember(a)) return false;   // 2026-12-22：旁路/中央军成员不入流寇
                Kingdom prevK = null; City prevC = null;
                try { prevK = a.kingdom; prevC = a.city; } catch { }
                a.joinCity(null);
                a.joinKingdom(band);
                if (pTile != null) a.setCurrentTilePosition(pTile);
                // 2026-12-22 列传：落草为寇（记在原属国名下 → 原国列传可见）
                try
                {
                    if (a.data != null && prevK != null && prevK != band && prevK.data != null)
                        ZongFaZhiExt.Chronicle.Ext1Chronicle.RecordDeed(a.data.id, a.name ?? "?", prevK, prevC, "bandit",
                            "落草为寇，入「" + (band.name ?? "?") + "」");
                }
                catch { }
                return true;
            }
            catch { return false; }
        }

        // ═══════════ 粮（公库 / 营寨城内存粮）═══════════

        private static void FoodTick(Kingdom k, int year)
        {
            int members = CountMembers(k);
            int since = GetSince(k);
            City camp = GetCamp(k);

            if (camp != null)
            {
                int left = 0;
                try { left = camp.countFoodTotal(); } catch { }
                if (year != since)
                {
                    int baseFood = (int)Math.Floor(members * BaseFoodPerHead);
                    if (baseFood > 0) AddFoodToCamp(camp, baseFood);
                    try { left = camp.countFoodTotal(); } catch { }
                }
                if (left <= 0 && year != since)
                {
                    HandleHungry(k, year, members);
                }
                else
                {
                    try { k.data.set(KeyHungry, 0); } catch { }
                }
                return;
            }

            // 无寨：公库（草创当年宽限）
            if (year == since) { FeedMembers(k); return; }   // 草创宽限：家底粮管这一年；补营养免得饿死
            int food = GetFood(k);
            food += (int)Math.Floor(members * BaseFoodPerHead);
            food -= (int)Math.Ceiling(members * FoodPerHead);
            if (food < 0)
            {
                SetFood(k, 0);
                HandleHungry(k, year, members);
            }
            else
            {
                SetFood(k, food);
                try { k.data.set(KeyHungry, 0); } catch { }
                FeedMembers(k);   // 粮够 → 补 nutrition（无城吃不到城粮）
            }
        }

        private static void HandleHungry(Kingdom k, int year, int members)
        {
            int hy = 0;
            try { k.data.get(KeyHungry, out hy, 0); } catch { }
            hy++;
            try { k.data.set(KeyHungry, hy); } catch { }

            double pct = hy <= 1 ? 0.25 : (hy == 2 ? 0.45 : 0.55);
            int drop = (int)Math.Ceiling(members * pct);
            if (drop < 1) drop = 1;
            int removed = DropMembers(k, drop);
            if (removed > 0) AddAnnals(k, year, "乏食，众散" + removed + "人。");
        }

        private static int DropMembers(Kingdom k, int pWant)
        {
            List<Actor> pool = new List<Actor>();
            try
            {
                Actor king = null; try { king = k.king; } catch { }
                if (k.units != null)
                {
                    for (int i = 0; i < k.units.Count; i++)
                    {
                        Actor a = k.units[i];
                        if (a == null || a.data == null || a.asset == null) continue;
                        try { if (!a.isAlive() || a.asset.is_boat || a == king) continue; } catch { continue; }
                        pool.Add(a);
                    }
                }
            }
            catch { return 0; }

            int removed = 0;
            for (int i = 0; i < pool.Count && removed < pWant; i++)
            {
                int j = UnityEngine.Random.Range(i, pool.Count);
                Actor tmp = pool[i]; pool[i] = pool[j]; pool[j] = tmp;
                Actor a = pool[i];
                try
                {
                    Kingdom wild = null;
                    try { wild = World.world.kingdoms_wild.get(a.asset.kingdom_id_wild); } catch { }
                    a.joinCity(null);
                    if (wild != null) a.joinKingdom(wild);
                    removed++;
                }
                catch { }
            }
            return removed;
        }

        private static bool AddFoodToCamp(City camp, int pAmount)
        {
            if (camp == null || pAmount <= 0) return false;
            try
            {
                HashSet<string> ids = null;
                try { ids = camp.getMainSubspecies().getAllowedFoodByDiet(); } catch { }
                if (ids != null)
                {
                    foreach (string fid in ids)
                    {
                        if (string.IsNullOrEmpty(fid)) continue;
                        try { camp.addResourcesToRandomStockpile(fid, pAmount); return true; } catch { }
                    }
                }
            }
            catch { }
            return false;
        }

        // ═══════════ 扎寨 / 弃寨 ═══════════

        private static void TryCamp(Kingdom k, int year)
        {
            City camp = GetCamp(k);
            if (camp == null)
            {
                if (CountMembers(k) >= CampMinMembers && GetFood(k) >= CampMinFood)
                {
                    if (UnityEngine.Random.value < CampChance) TryFoundCamp(k, year);
                }
                return;
            }

            bool siege = false;
            try { siege = camp.being_captured_by != null; } catch { }
            bool starve = false;
            try { starve = camp.countFoodTotal() <= 0; } catch { }
            bool wander = UnityEngine.Random.value < CampWanderChance;

            if (siege || starve || wander)
                AbandonCamp(k, year, siege ? "官军围剿" : (starve ? "粮尽" : "移营"));
        }

        private static TileZone PickCampZone(WorldTile pFrom)
        {
            TileZone best = null;
            float bestD = float.MaxValue;
            try
            {
                List<TileZone> zones = World.world.zone_calculator.zones;
                if (zones == null) return null;
                for (int i = 0; i < zones.Count; i++)
                {
                    TileZone z = zones[i];
                    if (z == null) continue;
                    bool hasCity = false;
                    try { hasCity = z.hasCity(); } catch { }
                    if (hasCity) continue;
                    try { if (z.tiles_with_ground < CampMinZoneGround) continue; } catch { continue; }
                    WorldTile ct = null;
                    try { ct = z.centerTile; } catch { }
                    if (ct == null) continue;
                    try
                    {
                        if (ct.region == null || ct.region.island == null) continue;
                        if (ct.region.island.getTileCount() < CampMinIsland) continue;
                    }
                    catch { continue; }
                    float d = Math.Abs(ct.x - pFrom.x) + Math.Abs(ct.y - pFrom.y);
                    if (d > 45f) continue;
                    if (d < bestD) { bestD = d; best = z; }
                }
            }
            catch { }
            return best;
        }

        private static bool TryFoundCamp(Kingdom k, int year)
        {
            if (CountMembers(k) < CampMinMembers) return false;
            if (GetFood(k) < CampMinFood && GetCamp(k) == null) return false;

            Actor king = null;
            try { king = k.king; } catch { }
            if (king == null)
            {
                Actor best = PickStrongest(k);
                if (best == null) return false;
                try { SetBanditKing(k, best); } catch { }
                king = best;
            }
            WorldTile kt = null;
            try { kt = king.current_tile; } catch { }
            if (kt == null) return false;

            TileZone zone = PickCampZone(kt);
            if (zone == null) return false;

            City camp = null;
            try { camp = World.world.cities.buildNewCity(king, zone); }
            catch (Exception e) { ExtLog.Debug("Bandit.FoundCamp: " + e.Message); }
            if (camp == null || camp.data == null) return false;

            // 2026-12-20：营寨另起名（原版 buildNewCity 会与已有城重名，如「河东城」）→ 「{诞生城镇}营寨」
            try
            {
                string on = string.Empty;
                k.data.get(KeyOrig, out on, string.Empty);
                if (!string.IsNullOrEmpty(on)) camp.setName(on + "营寨");
            }
            catch { }

            try { camp.data.set(StateKindSystem.KeyCityKind, StateKindSystem.ValueBanditCamp); } catch { }
            try { k.data.set(KeyCamp, camp.getID()); } catch { }

            // 部众入寨（原版：无 units 的城会 turnCityToNeutral）
            List<Actor> everyone = new List<Actor>();
            try { if (k.units != null) for (int i = 0; i < k.units.Count; i++) everyone.Add(k.units[i]); } catch { }
            for (int i = 0; i < everyone.Count; i++)
            {
                Actor a = everyone[i];
                if (a == null || a.data == null || a.asset == null) continue;
                try { if (!a.isAlive() || a.asset.is_boat) continue; } catch { continue; }
                try { a.joinCity(camp); } catch { }
            }

            int f = GetFood(k);
            if (f > 0 && AddFoodToCamp(camp, f)) SetFood(k, 0);

            CampsFounded++;
            AddAnnals(k, year, "扎寨于" + SafeCityName(camp) + "，立营（众" + CountMembers(k) + "人）。");
            ExtLog.Info("Bandit: [" + k.name + "] 扎寨 → [" + SafeCityName(camp) + "]（众 " + CountMembers(k) + "）");
            return true;
        }

        private static void AbandonCamp(Kingdom k, int year, string pReason)
        {
            City camp = GetCamp(k);
            if (camp == null) return;
            // 2026-12-27实机：弃寨先迁部众、拆建筑再removeObject，等旧钩子时城账/居民已被改小。
            // 在部众离城前先按既有清偿规则接管这座即将剔除的营寨；王国本体仍由后续灭绝/招安结算。
            try { ZongFaZhiExt.Economy.FiscalContinuitySystem.PreSettleCityBeforeExternalCleanup(camp); } catch { }

            // 1) 部众离城（仍属流寇国，不 joinCity 别城）
            try
            {
                List<Actor> us = new List<Actor>();
                foreach (Actor a in camp.getUnits()) if (a != null) us.Add(a);
                for (int i = 0; i < us.Count; i++)
                {
                    try { us[i].joinCity(null); } catch { }
                }
            }
            catch { }

            // 2) 拆建筑（走原版移除流程）
            try
            {
                List<TileZone> zones = camp.zones;
                if (zones != null)
                {
                    for (int zi = 0; zi < zones.Count; zi++)
                    {
                        TileZone z = zones[zi];
                        if (z == null || z.tiles == null) continue;
                        for (int ti = 0; ti < z.tiles.Length; ti++)
                        {
                            WorldTile t = z.tiles[ti];
                            if (t == null || !t.hasBuilding()) continue;
                            try { t.building.startDestroyBuilding(); } catch { }
                        }
                    }
                }
            }
            catch { }

            // 3) 城内存粮折回公库
            int left = 0;
            try { left = camp.countFoodTotal(); } catch { }
            SetFood(k, GetFood(k) + left);

            string cname = SafeCityName(camp);

                // 4) 移除营寨（2026-12-24：下面 AddAnnals 已记本纪/实录，先打凭证免 removeObject 兜底重记）
                try { ZongFaZhiExt.Chronicle.CityPerishedChronicle.MarkRecorded(camp); } catch { }
            try { World.world.cities.removeObject(camp); } catch { }
            ZongFaZhiExt.Cities.StrongholdSystem.RefreshSmoothCityBordersAfterRemoval();
            try { k.data.set(KeyCamp, -1L); } catch { }

            // 5) 弃寨 → 清空仇恨
            ClearGrudge(k);

            CampsAbandoned++;
            AddAnnals(k, year, "弃" + cname + "寨（" + pReason + "），仇怨尽释。");
            ExtLog.Info("Bandit: [" + k.name + "] 弃寨 [" + cname + "]（" + pReason + "）→ 仇怨尽释");
        }

        // ═══════════ 超过 50 → 尝试建国 ═══════════

        /// <summary>2026-12-20：把流寇在账本里的「朝」改写为「流寇本身」——无氏、无朝号，名=流寇国号。
        /// 起因：起事王国经原版开国账本会得到「吉氏唐国」这类朝名（houseSurname + realm）→ 天下年表条形图「X氏X国」。
        /// 只改该王国最后一个朝（建置朝）的 realm/firstName/lastName/houseSurname，并同步 nameHistory 末项。
        /// 建国转正后以新国号再写一次（此后走正常宗法账本）；灭国时再写一次（死后的条形图也是流寇名）。</summary>
        private static void RelabelBanditLedger(Kingdom k, string pName, int pYear, int pSince, bool pFixRecords = false)
        {
            try { if (k != null && k.data != null) RelabelBanditLedgerRecord(k.getID(), pName, pSince, pFixRecords); } catch { }
        }

        private static void RelabelBanditLedgerRecord(long pKingdomId, string pName, int pSince, bool pFixRecords = false)
        {
            try
            {
                if (pKingdomId < 0L || string.IsNullOrEmpty(pName)) return;
                Chinese_Name.debug.CountryRecord rec;
                if (!Chinese_Name.debug.LineageLedger.TryGetCountry(pKingdomId, out rec) || rec == null) return;
                if (rec.dynasties != null && rec.dynasties.Count > 0)
                {
                    Chinese_Name.debug.DynastyRecord d = rec.dynasties[rec.dynasties.Count - 1];
                    if (d != null)
                    {
                        d.realm = pName;
                        d.firstName = pName;
                        d.lastName = pName;
                        d.houseSurname = string.Empty;
                        if (pSince > 0) d.foundedYear = pSince;
                    }
                }
                if (rec.nameHistory != null)
                {
                    if (rec.nameHistory.Count == 0) rec.nameHistory.Add(pName);
                    else rec.nameHistory[rec.nameHistory.Count - 1] = pName;
                }
                // 2026-12-21：KingdomLedger.name 是国史《XX》实录/标题取的国号；流寇 setName 后它没跟着改 →
                //   国史会显示旧国号（如 汝南城黄巾盗 的国史成了《鲁国》）。这里同步。
                Chinese_Name.debug.KingdomLedger led = null;
                try { Chinese_Name.debug.LineageLedger.TryGet(pKingdomId, out led); } catch { }
                if (led != null && !string.IsNullOrEmpty(pName)) led.name = pName;
                // 起事新朝：第一任（起事王）的 record.realm 还是建号时的随机旧朝号（唐/郭/九江…）→ 改成贼号。
                if (pFixRecords && led != null && led.records != null && led.records.Count > 0)
                {
                    for (int ri = 0; ri < led.records.Count; ri++)
                    {
                        Chinese_Name.debug.ReignRecord rr = led.records[ri];
                        if (rr == null) continue;
                        if (rr.accessionKind == "DynastyFounded" || rr.accessionKind == "Usurped" || rr.accessionKind == "CoupFoundedDynasty") continue;
                        rr.realm = pName;
                    }
                }
            }
            catch (Exception e) { try { ExtLog.Debug("Bandit.RelabelLedger: " + e.Message); } catch { } }
        }

        private static bool IsBanditName(string pName)
        {
            if (string.IsNullOrEmpty(pName)) return false;
            char c = pName[pName.Length - 1];
            return c == '贼' || c == '寇' || c == '盗' || c == '匪';
        }

        /// <summary>2026-12-20：每年扫一次账本标签 —— ① 现存流寇：朝名改回流寇国号（无氏）；② 旧档已灭的流寇：
        /// 账本 CountryEvent 里名字带 贼/寇/盗/匪（起事名）的 → 把它的朝名改回流寇名（免「X氏X国」条形）。
        /// 这样无需新开档：旧档里的流寇/流寇出身国 天下年表条形也变回流寇名。</summary>
        private static void SweepBanditLedgerLabels(int year)
        {
            try
            {
                if (!Chinese_Name.debug.LineageLedger.WorldReady) return;
                var records = Chinese_Name.debug.LineageLedger.Countries();
                if (records == null) return;
                for (int i = 0; i < records.Count; i++)
                {
                    var rec = records[i];
                    if (rec == null || rec.kingdomId < 0L) continue;
                    try
                    {
                        Kingdom k = World.world != null && World.world.kingdoms != null ? World.world.kingdoms.get(rec.kingdomId) : null;
                        if (k != null && k.data != null && IsBandit(k))
                        {
                            RelabelBanditLedger(k, k.name, year, GetSince(k));
                            continue;
                        }
                        if (rec.dynasties == null || rec.dynasties.Count == 0) continue;
                        var last = rec.dynasties[rec.dynasties.Count - 1];
                        if (last == null) continue;
                        // 旧档：账本 lastName / nameHistory 其实已是流寇名（…贼/寇/盗/匪），但 realm+houseSurname 还是开国时那套
                        //   → dynastyName 拼出「X氏X国」。直接按 lastName 的流寇名重写（无氏、无朝号）。
                        if (IsBanditName(last.lastName))
                        {
                            RelabelBanditLedgerRecord(rec.kingdomId, last.lastName, 0);
                            continue;
                        }
                        if (last.endKind != "Removed" && last.endKind != "DynastyFall") continue;
                        string bn = null;
                        try
                        {
                            var evs = Chinese_Name.debug.LineageLedger.CountryEvents(rec.kingdomId);
                            for (int j = 0; evs != null && j < evs.Count; j++)
                            {
                                string nm = evs[j] != null ? evs[j].newName : null;
                                if (IsBanditName(nm)) { bn = nm; break; }
                            }
                        }
                        catch { }
                        if (bn != null) RelabelBanditLedgerRecord(rec.kingdomId, bn, 0);
                    }
                    catch { }
                }
            }
            catch { }
        }

        /// <summary>2026-12-20：流寇建国时的账本重置 —— 王国 ID 可能复用自已亡旧国（账本里还挂着旧朝旧帝→「传承」乱）。
        /// 清掉旧账 → 以新国号 RecordCountryFounded → 以现任流寇王为开国首任 RecordAccession（previous 空）。</summary>
        private static void ResetLedgerAtFounding(Kingdom k, string pName, int pYear)
        {
            try
            {
                if (k == null || k.data == null || string.IsNullOrEmpty(pName)) return;
                long id = k.getID();
                Chinese_Name.debug.LineageLedger.ForgetCountry(id);
                string founder = null;
                Actor king = null;
                try { king = k.king; } catch { }
                if (king != null && king.data != null) founder = king.getName();
                Chinese_Name.debug.LineageLedger.RecordCountryFounded(id, pName, pYear, "流寇众逾五十，去贼号，建国", null, "Founded");
                if (king != null && king.data != null && king.isAlive())
                {
                    try { Chinese_Name.debug.LineageLedger.RecordAccession(k, -1L, string.Empty, king, false, false, null); }
                    catch (Exception e) { try { ExtLog.Debug("Bandit.ResetLedger accession: " + e.Message); } catch { } }
                }
            }
            catch (Exception e) { try { ExtLog.Debug("Bandit.ResetLedgerAtFounding: " + e.Message); } catch { } }
        }

        private static void TryFoundState(Kingdom k, int year)
        {
            if (CountMembers(k) <= MaxMembers) return;

            City camp = GetCamp(k);
            City newCity = null;

            if (camp != null)
            {
                newCity = camp;
            }
            else
            {
                Actor king = null;
                try { king = k.king; } catch { }
                WorldTile kt = null;
                if (king != null) { try { kt = king.current_tile; } catch { } }
                if (kt == null) return;

                TileZone zone = PickCampZone(kt);
                if (zone == null)
                {
                    // 2026-12-20（D21）：无地可立 → 「攻最近城」：记下目标，本年劫掠以夺城；得手即占城建国
                    long sid = -1L;
                    if (_seizeTargets.TryGetValue(k.getID(), out sid) && GetCity(sid) == null) _seizeTargets.Remove(k.getID());
                    if (!_seizeTargets.ContainsKey(k.getID()))
                    {
                        City tgt = PickRaidTarget(k);
                        if (tgt != null && tgt.kingdom != null && tgt.kingdom != k)
                        {
                            _seizeTargets[k.getID()] = tgt.getID();
                            ExtLog.Info("Bandit: [" + k.name + "] 众逾五十欲建国，无地可立 → 欲攻占 [" + tgt.name + "] 以为国");
                        }
                        else
                        {
                            ExtLog.Info("Bandit: [" + k.name + "] 众逾五十欲建国，然附近无地可立、亦无城可攻 —— 暂留为寇，来年再试");
                        }
                    }
                    return;
                }
                try { newCity = World.world.cities.buildNewCity(king, zone); } catch (Exception e) { ExtLog.Debug("Bandit.FoundState: " + e.Message); }
                if (newCity == null || newCity.data == null) return;

                // 全员入城
                List<Actor> everyone = new List<Actor>();
                try { if (k.units != null) for (int i = 0; i < k.units.Count; i++) everyone.Add(k.units[i]); } catch { }
                for (int i = 0; i < everyone.Count; i++)
                {
                    Actor a = everyone[i];
                    if (a == null || a.data == null || a.asset == null) continue;
                    try { if (!a.isAlive() || a.asset.is_boat) continue; } catch { continue; }
                    try { a.joinCity(newCity); } catch { }
                }
                int f = GetFood(k);
                if (f > 0 && AddFoodToCamp(newCity, f)) SetFood(k, 0);
                try { k.data.set(KeyCamp, newCity.getID()); } catch { }
            }

            FinishFoundState(k, newCity, year, "定居");
        }

        /// <summary>建国收尾：城不再是营寨、王国 ClearManual → 自动判种（地形）、国号去掉 贼/寇，从流寇转为正常国。</summary>
        private static void FinishFoundState(Kingdom k, City city, int year, string pHow)
        {
            if (k == null || k.data == null || city == null || city.data == null) return;

            try { city.data.set(StateKindSystem.KeyCityKind, StateKindSystem.ValueAgrarian); } catch { }
            try { k.data.set(KeyCamp, -1L); } catch { }
            try { _seizeTargets.Remove(k.getID()); } catch { }

            string orig = string.Empty, self = string.Empty;
            try { k.data.get(KeyOrig, out orig, string.Empty); } catch { }
            try { k.data.get(KeySelf, out self, string.Empty); } catch { }

            // 2026-12-21：流寇建国 = 改朝。放在 ClearManual 之前：此时仍 IsBandit → setKing 的 AllowSetKing 流寇放行；
            //   若此时王已阵亡（攻占/乱战里死掉 → 之前的改朝块被跳过 → 国号不改），先按强者继承选新王并直接记成改朝。
            string oldName = k.name ?? string.Empty;
            string oldRealm = string.Empty;
            try
            {
                Chinese_Name.debug.CountryRecord crec;
                if (Chinese_Name.debug.LineageLedger.TryGetCountry(k.getID(), out crec) && crec != null)
                    oldRealm = crec.Realm() ?? string.Empty;
            }
            catch { }
            string newName = null;
            try
            {
                Actor king = null;
                try { king = k.king; } catch { }
                bool alive = king != null && king.data != null && king.isAlive();
                Actor sk = alive ? king : PickStrongest(k);
                string newSurname = string.Empty;
                if (sk != null && sk.data != null)
                {
                    try { newSurname = Chinese_Name.lineage.SuccessionEffects.SurnameOf(sk) ?? string.Empty; } catch { }
                }
                Chinese_Name.debug.LineageLedger.CurrentAccessionKind = "DynastyFounded";
                Chinese_Name.debug.LineageLedger.CurrentFoundingCause = "Founded";
                Chinese_Name.debug.LineageLedger.CurrentHouseSurname = newSurname;
                try
                {
                    if (alive)
                    {
                        try { Chinese_Name.debug.LineageLedger.EndReign(k, king, "DynastyFall"); } catch { }
                        try
                        {
                            Chinese_Name.debug.LineageLedger.RecordAccession(k, -1L, string.Empty, king, false, false,
                                accept => Chinese_Name.utils.RealmNamer.GenerateName(k, accept));
                        }
                        catch (Exception e1) { try { ExtLog.Info("Bandit.FoundDynastyChange accession: " + e1.Message); } catch { } }
                    }
                    else
                    {
                        // 王已阵亡/空悬：EnsureKing → SetBanditKing 保留 DynastyFounded 上下文 → after_set_king 直接记成改朝
                        try { EnsureKing(k, year); } catch (Exception e2) { try { ExtLog.Info("Bandit.FoundDynastyChange ensureKing: " + e2.Message); } catch { } }
                        if (k.king == null || k.king.data == null || !k.king.isAlive())
                        {
                            try
                            {
                                if (sk != null)
                                {
                                    k.setKing(sk);
                                    int q = 0; try { k.data.get(KeySeq, out q, 0); } catch { }
                                    try { k.data.set(KeySeq, q + 1); } catch { }
                                }
                            }
                            catch (Exception e3) { try { ExtLog.Info("Bandit.FoundDynastyChange setKing: " + e3.Message); } catch { } }
                        }
                    }
                }
                finally
                {
                    Chinese_Name.debug.LineageLedger.CurrentAccessionKind = string.Empty;
                    Chinese_Name.debug.LineageLedger.CurrentFoundingCause = string.Empty;
                    Chinese_Name.debug.LineageLedger.CurrentHouseSurname = string.Empty;
                }
                newName = k.name;
                // 2026-12-21：同一个王在旧朝也当过王 → RecordAccession 会置 restored=true → 国史/本纪把改国号写成「复辟」。
                //   建国改朝不是复辟：清掉 restored / restorationRole（改朝首任）。
                try
                {
                    Chinese_Name.debug.KingdomLedger led3;
                    if (Chinese_Name.debug.LineageLedger.TryGet(k.getID(), out led3) && led3 != null && led3.records != null && led3.records.Count > 0)
                    {
                        Chinese_Name.debug.ReignRecord r3 = led3.records[led3.records.Count - 1];
                        if (r3 != null && r3.accessionKind == "DynastyFounded") { r3.restored = false; r3.restorationRole = string.Empty; }
                    }
                }
                catch { }
                if (!string.IsNullOrEmpty(oldName) && !string.IsNullOrEmpty(newName) && oldName != newName)
                {
                    int cy = year;
                    try { int y0 = Date.getCurrentYear(); if (y0 > 0) cy = y0; } catch { }
                    Chinese_Name.debug.LineageLedger.RecordCountryDynastyChanged(k.getID(), oldRealm, oldName, newName, cy,
                        "流寇建国，去贼号，改朝为" + newName, "DynastyFall", string.Empty);
                    try
                    {
                        Chinese_Name.debug.CountryRecord crec2;
                        if (Chinese_Name.debug.LineageLedger.TryGetCountry(k.getID(), out crec2) && crec2 != null)
                        {
                            if (crec2.nameHistory == null) crec2.nameHistory = new List<string>();
                            if (crec2.nameHistory.Count == 0 || crec2.nameHistory[crec2.nameHistory.Count - 1] != newName)
                                crec2.nameHistory.Add(newName);
                        }
                    }
                    catch { }
                }
            }
            catch (Exception e) { try { ExtLog.Info("Bandit.FoundDynastyChange: " + e.Message); } catch { } }
            if (string.IsNullOrEmpty(newName)) newName = k.name ?? string.Empty;
            if (string.IsNullOrEmpty(newName) || newName == oldName)
            {
                // 改朝没走成 → 退路：至少把国号换成正常国号（orig+self），不能继续叫贼号
                string fb = orig + (string.IsNullOrEmpty(self) ? "国" : self);
                try { fb = NameUniqueness.MakeUnique(k, fb); k.setName(fb, true); } catch { }
                RelabelBanditLedger(k, k.name ?? fb, year, GetSince(k));
                try { ExtLog.Info("Bandit: [" + oldName + "] 建国改朝未成 → 退路国号 " + (k.name ?? fb)); } catch { }
            }

            StateKindSystem.ClearManual(k);
            StateKind newKind = StateKind.Agrarian;
            try { newKind = StateKindSystem.GetKind(k); } catch { }

            Founded++;
            AddAnnals(k, year, "众逾五十，" + (pHow ?? "定居") + "于" + SafeCityName(city) + "，去贼号，改国号为" + (k.name ?? newName) + "。");
            ExtLog.Info("Bandit: [" + k.name + "] 众逾五十 → 建国（" + StateKindSystem.Label(newKind) + "；城 " + SafeCityName(city) + "）");
        }

        // ═══════════ 灭 ═══════════

        private static void Extinct(Kingdom k, int year, string pReason)
        {
            if (k == null || k.data == null) return;
            try { if (k.isRekt() || !k.isAlive()) return; } catch { return; }

            // 2026-12-20 报错修（21:30 局 599 条 EnemyFinderContainer.getData NRE）：
            //   流寇刚灭就 removeObject → Kingdom.Dispose 把 asset 置 null；但它射出的箭（Projectile.kingdom = 已注销王国）
            //   还在飞 → EnemiesFinder.findEnemiesFrom → EnemyFinderContainer.getData 里 `_kingdom.asset...` → NRE。
            //   原版 Kingdom.isReadyForRemoval 本来就有 `projectiles.hasActiveProjectiles(this)` 这条前置；我们直接 removeObject 绕过了它。
            //   现在：还有己方弹道在飞 → 先不注销，来年 tick 再试（弹道最多几秒）。
            bool flying = false;
            try { flying = World.world.projectiles != null && World.world.projectiles.hasActiveProjectiles(k); } catch { }
            if (flying)
            {
                ExtLog.Info("Bandit: [" + k.name + "] 灭（尚有其弹道在飞，待散尽后注销）");
                return;
            }
            // 流寇专用清理会先拆所有城再removeObject；趁城/国库数据完整先按财政规则结算。
            try { ZongFaZhiExt.Economy.FiscalContinuitySystem.PreSettleBeforeExternalCleanup(k); } catch { }

            AddAnnals(k, year, "众散，人不满四，流寇遂灭。");
            Extincted++;
            RelabelBanditLedger(k, k.name, year, GetSince(k));
            // 灭后《实录》仍可看（kingdom 注销后 World.world.kingdoms.get 取不到 → 缓存文本）
            try
            {
                string ann = string.Empty; k.data.get(KeyAnnals, out ann, string.Empty);
                _deadAnnals[k.getID()] = ann;
                _deadNames[k.getID()] = k.name ?? string.Empty;
            }
            catch { }
            ExtLog.Info("Bandit: [" + k.name + "] 灭 —— " + pReason + "（部众 " + CountMembers(k) + " ≤ " + ExtinctAt + "）");

            // 清掉相关劫掠
            try
            {
                List<long> ids = new List<long>();
                foreach (var r in _raids.Values) if (r != null && !r.resolved && r.banditKingdomId == k.getID()) ids.Add(r.id);
                for (int i = 0; i < ids.Count; i++) { BanditRaid r; if (_raids.TryGetValue(ids[i], out r)) ResolveRaid(r); }
            }
            catch { }

            // 2026-12-20 22:35 局报错修（433 条 CityBehCheckLeader.tryGetClanLeader / City.getLoyalty / Kingdom.getAlliance NRE）：
            //   带营寨的流寇被灭 → 只 kingdoms.removeObject(k)：原版 makeSurvivorsToNomads 只遣散部众，**不管城**
            //   → 营寨城留着但 kingdom 已注销（pCity.kingdom 为 disposed）→ 城 update 的 getLoyalty / CityBehCheckLeader / 联盟特效 NRE。
            //   灭前先把营寨城拆干净（同 AbandonCamp 第 2–4 步；不发弃寨记录、不清仇——国已灭）。
            try
            {
                // 2026-12-21：流寇可能经原版 capture 占过普通城（如 沙州 / 新安城）—— 灭国时不只拆营寨，**所有城**都要拆掉。
                //   否则城留着而 kingdom 已注销 → 孤儿城 → CityBehCheckLeader.tryGetClanLeader / City.getLoyalty /
                //   SimObjectsZones.addUnit / UnitLayer.UpdateDirty / ProjectileManager.checkCollision 连锁 NRE。
                List<City> owned = new List<City>();
                try
                {
                    List<City> cs = k.cities;
                    if (cs != null)
                        for (int ci = 0; ci < cs.Count; ci++) { City c0 = cs[ci]; if (c0 != null && c0.data != null && c0.kingdom == k) owned.Add(c0); }
                }
                catch { }
                for (int ci = 0; ci < owned.Count; ci++)
                {
                    City c = owned[ci];
                    try
                    {
                        List<TileZone> zones = c.zones;
                        if (zones != null)
                        {
                            for (int zi = 0; zi < zones.Count; zi++)
                            {
                                TileZone z = zones[zi];
                                if (z == null || z.tiles == null) continue;
                                for (int ti = 0; ti < z.tiles.Length; ti++)
                                {
                                    WorldTile t = z.tiles[ti];
                                    if (t == null || !t.hasBuilding()) continue;
                                    try { t.building.startDestroyBuilding(); } catch { }
                                }
                            }
                        }
                    }
                    catch { }
                    // 2026-12-24：流寇灭国已有「众散…流寇遂灭」本纪条，城池随国除不另发逐城「城废」条。
                    try { ZongFaZhiExt.Chronicle.CityPerishedChronicle.MarkRecorded(c); } catch { }
                try { World.world.cities.removeObject(c); } catch (Exception e) { ExtLog.Debug("Bandit.Extinct city remove: " + e.Message); }
                ZongFaZhiExt.Cities.StrongholdSystem.RefreshSmoothCityBordersAfterRemoval();
                }
                try { k.data.set(KeyCamp, -1L); } catch { }
            }
            catch { }

            try { World.world.kingdoms.removeObject(k); } catch (Exception e) { ExtLog.Debug("Bandit.Extinct remove: " + e.Message); }
        }

        // ═══════════ 劫掠（BanditRaid）═══════════

        private static long GetRaidId(Actor a)
        {
            if (a == null || a.data == null) return -1L;
            try { long v = -1L; a.data.get(KeyRaidId, out v, -1L); return v; } catch { return -1L; }
        }

        private static bool HasActiveRaid(Kingdom band)
        {
            long id = 0L; try { id = band.getID(); } catch { }
            foreach (var r in _raids.Values)
                if (r != null && !r.resolved && r.banditKingdomId == id) return true;
            return false;
        }

        private static bool HasActiveRaidBetween(Kingdom band, Kingdom other)
        {
            long bId = 0L, oId = 0L;
            try { bId = band.getID(); oId = other.getID(); } catch { return false; }
            foreach (var r in _raids.Values)
                if (r != null && !r.resolved && r.banditKingdomId == bId && r.targetKingdomId == oId) return true;
            return false;
        }

        /// <summary>流寇 ↔ 被掠（记仇）国：持久敌对（弃寨清仇时清空）。</summary>
        public static bool IsBanditEnemyPair(Kingdom pA, Kingdom pB)
        {
            try
            {
                if (pA == null || pB == null || pA == pB) return false;
                Kingdom band, other;
                if (IsBandit(pA)) { band = pA; other = pB; }
                else if (IsBandit(pB)) { band = pB; other = pA; }
                else return false;
                if (other == null || other.data == null) return false;
                try { if (!other.isCiv()) return false; } catch { }
                long oid = other.getID();
                return IsGrudged(band, oid) || HasActiveRaidBetween(band, other);
            }
            catch { return false; }
        }

        /// <summary>劫掠窗口内的出手规则（同 RaidSystem.RaidAttackRule，只是把流寇队换成 bandit 的 party 标记）。</summary>
        public static int BanditAttackRule(BaseSimObject pAttacker, BaseSimObject pTarget)
        {
            if (pAttacker == null || pTarget == null || _raids.Count == 0) return 0;
            try
            {
                Actor atk = pAttacker.isActor() ? pAttacker.a : null;
                Actor tgt = pTarget.isActor() ? pTarget.a : null;
                long partyRaid = atk != null ? GetRaidId(atk) : -1L;

                if (atk != null && partyRaid > 0L)
                {
                    BanditRaid r = null;
                    if (!_raids.TryGetValue(partyRaid, out r) || r == null || r.resolved) return 0;
                    if (tgt != null)
                    {
                        if (tgt.city != null && tgt.city.getID() == r.targetCityId) return 1;
                        return -1;
                    }
                    if (pTarget.isBuilding())
                    {
                        City bc = null;
                        try { bc = pTarget.b != null ? pTarget.b.city : null; } catch { }
                        if (bc != null && bc.getID() == r.targetCityId) return 1;
                        return -1;
                    }
                    return -1;
                }

                if (atk != null && atk.city != null)
                {
                    long atkCity = atk.city.getID();
                    foreach (var rr in _raids.Values)
                    {
                        if (rr == null || rr.resolved || rr.targetCityId != atkCity) continue;
                        if (tgt != null && GetRaidId(tgt) == rr.id) return 1;
                        if (tgt != null) return -1;
                        return -1;
                    }
                }
            }
            catch { }
            return 0;
        }

        private static void TryRaid(Kingdom k, int year)
        {
            if (HasActiveRaid(k)) return;
            int last = 0;
            try { k.data.get(KeyRaidYear, out last, 0); } catch { }
            if (last == year) return;

            int members = CountMembers(k);
            if (members < RaidMinMembers) return;

            bool firstYear = GetSince(k) == year;
            City target = null;
            long seizeId = -1L;
            if (_seizeTargets.TryGetValue(k.getID(), out seizeId))
            {
                City sc = GetCity(seizeId);
                if (sc != null && sc.kingdom != null && sc.kingdom != k) target = sc;   // 夺城目标：必发
                else _seizeTargets.Remove(k.getID());
            }
            if (target == null)
            {
                if (!firstYear && UnityEngine.Random.value > RaidChance) return;
                target = PickRaidTarget(k);
            }
            if (target == null)
            {
                try { ExtLog.Info("Bandit: [" + k.name + "] 无城可掠（" + RaidMaxDist + " 格内无目标）"); } catch { }
                return;
            }

            Actor king = null;
            try { king = k.king; } catch { }
            if (king == null) king = PickStrongest(k);
            if (king == null) return;

            int want = Math.Min(RaidMaxParty, Math.Max(3, (int)Math.Ceiling(members * 0.6)));
            List<Actor> party = new List<Actor>();
            party.Add(king);
            try
            {
                if (k.units != null)
                {
                    for (int i = 0; i < k.units.Count && party.Count < want; i++)
                    {
                        Actor a = k.units[i];
                        if (a == null || a.data == null || a.asset == null || a == king) continue;
                        try { if (!a.isAlive() || a.asset.is_boat || a.isBaby()) continue; } catch { continue; }
                        party.Add(a);
                    }
                }
            }
            catch { }
            if (party.Count == 0) return;

            List<WorldTile> spots = PickTiles(target, party.Count);
            if (spots.Count == 0) return;

            BanditRaid raid = new BanditRaid
            {
                id = _nextRaidId++,
                banditKingdomId = k.getID(),
                targetKingdomId = target.kingdom != null ? target.kingdom.getID() : -1L,
                targetCityId = target.getID(),
                targetCityName = SafeCityName(target),
                year = year,
                startTime = WorldTime(),
                endTime = WorldTime() + RaidDurationSeconds,
                force = party.Count,
                leaderId = king.getID(),
                leaderName = king.name ?? string.Empty
            };

            for (int i = 0; i < party.Count; i++)
            {
                Actor a = party[i];
                try
                {
                    a.setCurrentTilePosition(spots[i % spots.Count]);
                    a.data.set(KeyRaidId, raid.id);
                }
                catch { }
            }

            _raids[raid.id] = raid;
            try { k.data.set(KeyRaidYear, year); } catch { }
            RaidsStarted++;

            ExtLog.Info("Bandit: [" + k.name + "] 王[" + raid.leaderName + "] 率 " + party.Count + " 人掠 [" + target.name + "]（守军 " + SafeWarriors(target) + "）");
            try { WorldTip.showNowTop("流寇入寇：[" + k.name + "] 掠 [" + target.name + "]（" + party.Count + " 人）", false); } catch { }
        }

        private static string SafeWarriors(City c) { try { return c.countWarriors().ToString(); } catch { return "?"; } }

        private static City PickRaidTarget(Kingdom k)
        {
            Actor king = null; try { king = k.king; } catch { }
            WorldTile kt = null;
            if (king != null) { try { kt = king.current_tile; } catch { } }
            if (kt == null) return null;

            City best = null;
            double bestScore = double.NegativeInfinity;
            try
            {
                List<City> cs = World.world.cities.list;
                if (cs == null) return null;
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive()) continue; } catch { continue; }
                    Kingdom ck = null; try { ck = c.kingdom; } catch { }
                    if (ck == null || ck == k) continue;
                    try { if (!ck.isCiv() || ck.isRekt() || !ck.isAlive()) continue; } catch { continue; }
                    if (IsBandit(ck)) continue;

                    WorldTile ct = null; try { ct = c.getTile(false); } catch { }
                    if (ct == null) continue;
                    int dist = Math.Abs(ct.x - kt.x) + Math.Abs(ct.y - kt.y);
                    if (dist > RaidMaxDist) continue;

                    int pop = 0, war = 0;
                    try { pop = c.getPopulationPeople(); } catch { }
                    try { war = c.countWarriors(); } catch { }
                    if (pop <= 0) continue;

                    double score = pop * 1.0 - war * 3.0 - dist * 0.6 + UnityEngine.Random.Range(0f, 6f);
                    if (score > bestScore) { bestScore = score; best = c; }
                }
            }
            catch { }
            return best;
        }

        private static List<WorldTile> PickTiles(City c, int pWant)
        {
            List<WorldTile> all = new List<WorldTile>();
            try
            {
                if (c.zones != null)
                {
                    for (int zi = 0; zi < c.zones.Count; zi++)
                    {
                        TileZone z = c.zones[zi];
                        if (z == null || z.tiles == null) continue;
                        for (int ti = 0; ti < z.tiles.Length; ti++)
                        {
                            WorldTile t = z.tiles[ti];
                            if (t == null) continue;
                            try { if (t.is_liquid) continue; } catch { continue; }
                            all.Add(t);
                        }
                    }
                }
            }
            catch { }
            List<WorldTile> result = new List<WorldTile>();
            if (all.Count == 0) return result;
            for (int i = 0; i < pWant && all.Count > 0; i++)
            {
                int j = UnityEngine.Random.Range(0, all.Count);
                result.Add(all[j]);
                all.RemoveAt(j);
            }
            return result;
        }

        private static void RaidPoll()
        {
            if (_raids.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            if (now < _nextRaidPoll) return;
            _nextRaidPoll = now + 0.5f;

            double wt = WorldTime();
            List<BanditRaid> done = null;
            foreach (var r in _raids.Values)
            {
                if (r == null || r.resolved) continue;
                bool timeout = wt >= r.endTime;
                bool wiped = CountAliveParty(r) <= 0;
                bool retreat = r.force > 0 && r.raiderDeaths >= Math.Max(1, r.force / 2);
                if (timeout || wiped || retreat)
                {
                    if (done == null) done = new List<BanditRaid>();
                    done.Add(r);
                }
            }
            if (done != null)
                for (int i = 0; i < done.Count; i++) ResolveRaid(done[i]);
        }

        private static int CountAliveParty(BanditRaid r)
        {
            int n = 0;
            try
            {
                List<Actor> units = World.world.units.getSimpleList();
                if (units == null) return 0;
                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    if (a == null || a.data == null) continue;
                    if (GetRaidId(a) != r.id) continue;
                    bool alive = false; try { alive = a.isAlive(); } catch { }
                    if (alive) n++;
                }
            }
            catch { }
            return n;
        }

        private static void ResolveRaid(BanditRaid r)
        {
            if (r == null || r.resolved) return;
            r.resolved = true;
            _raids.Remove(r.id);

            try
            {
                try
                {
                    List<Actor> units = World.world.units.getSimpleList();
                    if (units != null)
                    {
                        for (int i = 0; i < units.Count; i++)
                        {
                            Actor a = units[i];
                            if (a == null || a.data == null) continue;
                            if (GetRaidId(a) == r.id) { try { a.data.set(KeyRaidId, -1L); } catch { } }
                        }
                    }
                }
                catch { }

                Kingdom band = GetKingdom(r.banditKingdomId);
                City target = GetCity(r.targetCityId);
                Kingdom targetK = GetKingdom(r.targetKingdomId);

                double victimScore = r.victimWarriorDeaths * 1.0 + r.victimCivilianDeaths * 0.5 + r.victimHousesDestroyed * 1.0;
                double raiderScore = r.raiderDeaths * 1.0;
                double G = victimScore - raiderScore;
                double kk = Math.Max(0.0, Math.Min(1.0, G / 15.0));

                int nHomeless = 0, nFood = 0, nGold = 0;
                if (band != null && target != null && kk > 0.0)
                {
                    nHomeless = TakeHomelessToBandit(target, band, kk);
                    nFood = TakeFoodFromCity(target, band, kk);
                    nGold = TakeGoldFromCity(target, band, kk);
                    if (targetK != null) AddGrudge(band, targetK.getID());
                    try { target.data.set("ext1_raid_sacked_year", CurrentYear()); } catch { }
                }

                // 2026-12-20：>50 流寇无地可立 → 攻占最近城；劫掠得手（G>0）→ 夺城建国
                try
                {
                    long seizeId = -1L;
                    if (band != null && target != null && G > 0.0
                        && _seizeTargets.TryGetValue(band.getID(), out seizeId) && seizeId == target.getID())
                    {
                        _seizeTargets.Remove(band.getID());
                        try { target.joinAnotherKingdom(band, true); } catch (Exception e) { ExtLog.Debug("Bandit.Seize: " + e.Message); }
                        if (target.kingdom == band)
                        {
                            ExtLog.Info("Bandit: [" + band.name + "] 攻占 [" + target.name + "] → 建国");
                            FinishFoundState(band, target, r.year, "攻占");
                        }
                    }
                }
                catch { }

                if (band != null)
                {
                    if (kk > 0.0)
                    {
                        RaidsDone++;
                        AddAnnals(band, r.year, "掠" + r.targetCityName + "，得粮" + nFood + "、金" + nGold + "、众" + nHomeless + "；折" + r.raiderDeaths + "人。");
                    }
                    else
                    {
                        AddAnnals(band, r.year, "掠" + r.targetCityName + "不利，折" + r.raiderDeaths + "人。");
                    }
                }

                ExtLog.Info("Bandit: [" + (band != null ? band.name : "?") + "] 掠 [" + r.targetCityName + "] "
                    + (G > 0 ? "得手" : "受挫") + " —— 战果 " + G.ToString("0.0")
                    + "（被掠损失 " + victimScore.ToString("0.0") + " − 损失 " + raiderScore.ToString("0.0") + "）→ 系数 " + kk.ToString("0.00")
                    + "；掠 无家 " + nHomeless + "、粮 " + nFood + "、金 " + nGold);
            }
            catch (Exception e)
            {
                ExtLog.Debug("Bandit.ResolveRaid: " + e.Message);
            }
        }

        public static void NoteDeath(Actor pActor, AttackType pType)
        {
            if (pActor == null || pActor.data == null || _raids.Count == 0) return;
            try
            {
                long rid = GetRaidId(pActor);
                long aid = 0L;
                try { aid = pActor.data.id; } catch { }
                foreach (var r in _raids.Values)
                {
                    if (r == null || r.resolved) continue;
                    if (rid == r.id)
                    {
                        if (!r.countedDeathIds.Add(aid)) continue;
                        r.raiderDeaths++;
                        continue;
                    }
                    City c = null; try { c = pActor.city; } catch { }
                    if (c != null && c.getID() == r.targetCityId)
                    {
                        if (!r.countedDeathIds.Add(aid)) continue;
                        bool war = false; try { war = pActor.isWarrior(); } catch { }
                        if (war) r.victimWarriorDeaths++; else r.victimCivilianDeaths++;
                    }
                }
            }
            catch { }
        }

        public static void NoteHouseDestroyed(Building pBuilding)
        {
            if (pBuilding == null || _raids.Count == 0) return;
            try
            {
                City c = null; try { c = pBuilding.city; } catch { }
                if (c == null || c.data == null) return;
                long cid = c.getID();
                long bid = 0L; try { bid = pBuilding.data.id; } catch { }
                foreach (var r in _raids.Values)
                {
                    if (r == null || r.resolved || r.targetCityId != cid) continue;
                    if (bid > 0L && !r.destroyedHouseIds.Add(bid)) continue;
                    r.victimHousesDestroyed++;
                }
            }
            catch { }
        }

        private static int TakeHomelessToBandit(City pVictim, Kingdom pBand, double pK)
        {
            int moved = 0;
            try
            {
                int want = (int)Math.Floor(pVictim.countHomeless() * 0.6 * pK);
                if (want > 20) want = 20;
                if (want <= 0) return 0;

                Actor king = null; try { king = pBand.king; } catch { }
                WorldTile kt = null; if (king != null) { try { kt = king.current_tile; } catch { } }

                List<Actor> picked = new List<Actor>();
                foreach (Actor a in pVictim.getUnits())
                {
                    if (picked.Count >= want) break;
                    if (a == null || a.data == null || a.asset == null) continue;
                    try { if (!a.isAlive() || a.asset.is_boat || a.isBaby()) continue; } catch { continue; }
                    try { if (a.isKing() || a.isCityLeader()) continue; } catch { }
                    if (IsProtectedArmyMember(a)) continue;   // 2026-12-22：旁路/中央军成员不被劫掠走（他们无家，会被「掠 无家」顺手卷走 → 军籍被夺）
                    bool house = true; try { house = a.hasHouse(); } catch { }
                    if (house) continue;
                    picked.Add(a);
                }

                Kingdom prevK0 = null; try { prevK0 = pVictim.kingdom; } catch { }
                for (int i = 0; i < picked.Count; i++)
                {
                    Actor a = picked[i];
                    try
                    {
                        a.joinCity(null);
                        a.joinKingdom(pBand);
                        if (kt != null) a.setCurrentTilePosition(kt);
                        moved++;
                        try
                        {
                            if (a.data != null && prevK0 != null && prevK0.data != null)
                                ZongFaZhiExt.Chronicle.Ext1Chronicle.RecordDeed(a.data.id, a.name ?? "?", prevK0, pVictim, "bandit",
                                    "被掠入「" + (pBand.name ?? "?") + "」，落草为寇");
                        }
                        catch { }
                    }
                    catch { }
                }
            }
            catch { }
            return moved;
        }

        private static int TakeFoodFromCity(City pVictim, Kingdom pBand, double pK)
        {
            int taken = 0;
            try
            {
                int totalFood = pVictim.countFoodTotal();
                int want = (int)Math.Floor(totalFood * 0.3 * pK);
                if (want > 150) want = 150;
                if (want <= 0) return 0;

                HashSet<string> ids = null;
                try { ids = pVictim.getMainSubspecies().getAllowedFoodByDiet(); } catch { }
                if (ids == null) return 0;

                City camp = GetCamp(pBand);
                int remaining = want;
                foreach (string fid in ids)
                {
                    if (remaining <= 0) break;
                    if (string.IsNullOrEmpty(fid)) continue;
                    int avail = 0;
                    try { avail = pVictim.getResourcesAmount(fid); } catch { }
                    if (avail <= 0) continue;
                    int take = Math.Min(remaining, avail);
                    try
                    {
                        pVictim.takeResource(fid, take);
                        if (camp != null) camp.addResourcesToRandomStockpile(fid, take);
                        remaining -= take;
                        taken += take;
                    }
                    catch { }
                }
                if (camp == null && taken > 0) SetFood(pBand, GetFood(pBand) + taken);
            }
            catch { }
            return taken;
        }

        private static int TakeGoldFromCity(City pVictim, Kingdom pBand, double pK)
        {
            int taken = 0;
            try
            {
                int avail = pVictim.getResourcesAmount("gold");
                int want = (int)Math.Floor(avail * 0.3 * pK);
                if (want > 200) want = 200;
                if (want <= 0) return 0;
                pVictim.takeResource("gold", want);
                City camp = GetCamp(pBand);
                if (camp != null) { try { camp.addResourcesToRandomStockpile("gold", want); } catch { } }
                else SetGold(pBand, GetGold(pBand) + want);
                taken = want;
            }
            catch { }
            return taken;
        }

        // ═══════════ 命名 ═══════════

        private static readonly string[] SelfNames =
        {
            "赤眉", "黑风", "青衣", "白波", "黄巾", "飞燕", "铜马", "青犊", "五校", "黑山",
            "黄龙", "赤鬼", "白狼", "黑虎", "青蛇", "赤火", "白羽", "黑云", "青锋", "黄沙"
        };

        private static readonly string[] Suffixes = { "贼", "寇", "匪", "盗" };

        private static string RandomSelfName()
        {
            try { return SelfNames[UnityEngine.Random.Range(0, SelfNames.Length)]; } catch { return "赤眉"; }
        }

        private static string ComposeName(Kingdom k, string pOrig, string pSelf)
        {
            string suffix = Suffixes[UnityEngine.Random.Range(0, Suffixes.Length)];
            string nm = (pOrig ?? string.Empty) + (pSelf ?? string.Empty) + suffix;
            try { nm = NameUniqueness.MakeUnique(k, nm); } catch { }
            return nm;
        }

        /// <summary>灭后实录缓存（ChronicleVolumes 用）：kingdomId → 国号/实录文本。</summary>
        public static bool TryGetDeadAnnals(long pKingdomId, out string pName, out string pAnnals)
        {
            pName = null; pAnnals = null;
            try
            {
                if (_deadAnnals.TryGetValue(pKingdomId, out pAnnals))
                {
                    _deadNames.TryGetValue(pKingdomId, out pName);
                    return true;
                }
            }
            catch { }
            return false;
        }

        // ═══════════ 招安（2026-12-21）═══════════

        // 招安参数（用户拍板：每两年一次；招安方=皇帝优先+有接触的正常国；招安军驻招安方一城，营寨拆掉；
        //   军号={orig}+随机后缀；建国优先（TickBandit 的 TryFoundState 先跑，已建国 IsBandit=false 不再被招安）。
        public const string KeyAmnestyDenyYear = "ext1_bandit_amnesty_deny_year";
        public const string KeyAmnestyDenyBy = "ext1_bandit_amnesty_deny_by";
        public const int AmnestyMinMembers = 15;      // 部众 ≥15 才谈（太小 → 自散/被剿）
        public const int AmnestyCadenceYears = 2;     // 每两年评估一次
        public const int AmnestyDenyCooldown = 3;     // 被某国拒后，该国 3 年内不再招安此寇
        public const int AmnestyContactDist = 150;    // 与王所在格曼哈顿距离 ≤150 → 「有接触」

        private static readonly string[] AmnestyArmySuffixes =
        {
            "归义军", "招安军", "顺义军", "义从军", "归德军", "靖安军", "宁民军", "怀德军", "安义军", "归正军"
        };

        /// <summary>每年 YearTick 末尾调用：每两年一次，逐股 ≥15 人的流寇挑最优招安方（皇帝优先 / 记仇 / 交战 / 近）。</summary>
        internal static void TryAmnestyPass(int year)
        {
            if (year < 2) return;
            if (_lastAmnestyYear != int.MinValue && year - _lastAmnestyYear < AmnestyCadenceYears) return;
            _lastAmnestyYear = year;

            List<Kingdom> list = World.world.kingdoms.list;
            if (list == null) return;
            List<Kingdom> bands = new List<Kingdom>();
            for (int i = 0; i < list.Count; i++)
            {
                Kingdom k = list[i];
                if (k == null || k.data == null) continue;
                try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }
                if (!IsBandit(k)) continue;
                bands.Add(k);
            }
            for (int i = 0; i < bands.Count; i++)
            {
                try
                {
                    Kingdom k = bands[i];
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt() || !k.isAlive() || !IsBandit(k)) continue; } catch { continue; }
                    if (CountMembers(k) < AmnestyMinMembers) continue;
                    Actor king = null; try { king = k.king; } catch { }
                    if (king == null || king.data == null || !king.isAlive()) continue;   // 王位虚 → 下年 EnsureKing 后再说
                    Kingdom offerer = PickAmnestyOfferer(k, king, year);
                    if (offerer == null) continue;
                    OfferAmnesty(k, offerer, year);
                }
                catch (Exception e) { ExtLog.Debug("Bandit.AmnestyPass: " + e.Message); }
            }
        }

        private static bool IsAmnestyWar(Kingdom a, Kingdom b)
        {
            try
            {
                if (World.world == null || World.world.wars == null || a == null || b == null) return false;
                if (World.world.wars.getWar(a, b, false) != null) return true;
                return World.world.wars.getWar(b, a, false) != null;
            }
            catch { return false; }
        }

        private static bool IsAmnestyEmperor(Kingdom k)
        {
            try { return k != null && ZongFaZhiExt.Patches.MultiEmperorSystem.KnownEmperorIds.Contains(k.getID()); }
            catch { return false; }
        }

        /// <summary>招安方候选：有城、正常国；且与流寇有接触（交战/记仇/城距 ≤150）。皇帝优先，其次记仇/交战/近。</summary>
        private static Kingdom PickAmnestyOfferer(Kingdom k, Actor king, int year)
        {
            WorldTile kt = null; try { kt = king != null ? king.current_tile : null; } catch { }
            long bandId = k.getID();
            int denyYear = 0; long denyBy = -1L;
            try { k.data.get(KeyAmnestyDenyYear, out denyYear, 0); k.data.get(KeyAmnestyDenyBy, out denyBy, -1L); } catch { }

            List<Kingdom> list = World.world.kingdoms.list;
            if (list == null) return null;
            Kingdom best = null; double bestScore = double.NegativeInfinity;
            for (int i = 0; i < list.Count; i++)
            {
                Kingdom k2 = list[i];
                if (k2 == null || k2.data == null || k2 == k || k2.getID() == bandId) continue;
                try { if (k2.isRekt() || !k2.isAlive()) continue; } catch { continue; }
                if (IsBandit(k2)) continue;
                try { if (!IsAliveCiv(k2)) continue; } catch { continue; }

                int nd = int.MaxValue;
                City near = NearestAmnestyCity(k2, kt, out nd);
                if (near == null) continue;

                bool grudge = false; try { grudge = IsGrudged(k, k2.getID()); } catch { }
                bool war = IsAmnestyWar(k, k2);
                bool contact = kt != null && nd <= AmnestyContactDist;
                if (!(grudge || war || contact)) continue;

                if (denyBy == k2.getID() && denyYear > 0 && year - denyYear < AmnestyDenyCooldown) continue;

                bool emp = IsAmnestyEmperor(k2);
                double score = (emp ? 80.0 : 0.0) + (grudge ? 35.0 : 0.0) + (war ? 25.0 : 0.0) + (contact ? 20.0 : 0.0)
                    - Math.Min(70.0, nd * 0.35) + UnityEngine.Random.Range(0f, 6f);
                if (score > bestScore) { bestScore = score; best = k2; }
            }
            return best;
        }

        private static City NearestAmnestyCity(Kingdom pKingdom, WorldTile pFrom, out int pDist)
        {
            pDist = int.MaxValue;
            City best = null;
            try
            {
                if (pKingdom == null) return null;
                List<City> cs = pKingdom.cities;
                if (cs == null) return null;
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c.data == null) continue;
                    try { if (c.isRekt() || !c.isAlive()) continue; } catch { continue; }
                    int d = 9999;
                    if (pFrom != null)
                    {
                        WorldTile ct = null; try { ct = c.getTile(false); } catch { }
                        if (ct != null) d = Math.Abs(ct.x - pFrom.x) + Math.Abs(ct.y - pFrom.y);
                    }
                    if (d < pDist) { pDist = d; best = c; }
                }
            }
            catch { }
            return best;
        }

        /// <summary>
        /// 向一股流寇提出招安（自动/以后手动都走这里）：算流寇王接受概率 → 接受则 ExecuteAmnesty 并返回 true；
        /// 拒绝则记冷却 + annal，返回 false。约定 pBand=流寇、pOfferer=招安方（正常国）。
        /// </summary>
        public static bool OfferAmnesty(Kingdom pBand, Kingdom pOfferer, int pYear)
        {
            try
            {
                if (!Enabled || pBand == null || pBand.data == null || pOfferer == null || pOfferer.data == null) return false;
                if (pBand == pOfferer) return false;
                try { if (pBand.isRekt() || !pBand.isAlive()) return false; } catch { return false; }
                if (!IsBandit(pBand)) return false;
                try { if (pOfferer.isRekt() || !pOfferer.isAlive() || !IsAliveCiv(pOfferer)) return false; } catch { return false; }
                if (IsBandit(pOfferer)) return false;

                int members = CountMembers(pBand);
                if (members < AmnestyMinMembers) return false;

                Actor king = null; try { king = pBand.king; } catch { }
                if (king == null || king.data == null || !king.isAlive()) return false;

                WorldTile kt = null; try { kt = king.current_tile; } catch { }
                int nd = int.MaxValue;
                City city = NearestAmnestyCity(pOfferer, kt, out nd);
                if (city == null || city.data == null) return false;

                bool grudge = false; try { grudge = IsGrudged(pBand, pOfferer.getID()); } catch { }
                bool war = IsAmnestyWar(pBand, pOfferer);
                bool emp = IsAmnestyEmperor(pOfferer);

                // 流寇王接受概率（基础 35%，5%–90%）
                double p = 0.35;
                try { if (GetFood(pBand) < members * 0.5) p += 0.20; } catch { }
                if (members <= 30) p += 0.10;
                if (emp) p += 0.15;
                if (war) p += 0.05;
                if (members >= MaxMembers) p -= 0.20;   // 能建国的更不甘心
                if (GetCamp(pBand) != null) p -= 0.15;   // 有营寨/家业
                if (grudge) p -= 0.15;                   // 血债
                try { if (pOfferer.countCities() >= 3) p += 0.05; } catch { }
                p = Math.Max(0.05, Math.Min(0.90, p));

                if (UnityEngine.Random.value > p)
                {
                    try { pBand.data.set(KeyAmnestyDenyYear, pYear); pBand.data.set(KeyAmnestyDenyBy, pOfferer.getID()); } catch { }
                    AmnestyRefused++;
                    AddAnnals(pBand, pYear, "官府〔" + (pOfferer.name ?? "?") + "〕遣使招安，王" + (king.name ?? "?") + "拒之。");
                    ExtLog.Info("Bandit: 招安 被拒 [" + (pBand.name ?? "?") + "] ← " + (pOfferer.name ?? "?") + "（接受率 " + (int)Math.Round(p * 100) + "%）");
                    return false;
                }

                return ExecuteAmnesty(pBand, pOfferer, city, king, members, pYear);
            }
            catch (Exception e)
            {
                try { ExtLog.Warn("Bandit: OfferAmnesty 异常 " + e.Message); } catch { }
                return false;
            }
        }

        /// <summary>招安落地：本纪/国史 → 清战事 → 流寇国除（Amnesty）→ 部众入籍受降城 → 王率众编为旁路军 → 拆营寨 → 移交流寇国。</summary>
        private static bool ExecuteAmnesty(Kingdom k, Kingdom offerer, City city, Actor king, int members, int year)
        {
            string bandName = k.name ?? string.Empty;
            string targetName = offerer.name ?? string.Empty;
            string kingName = king.name ?? string.Empty;
            string cityName = SafeCityName(city);
            string orig = string.Empty; try { k.data.get(KeyOrig, out orig, string.Empty); } catch { }
            if (string.IsNullOrEmpty(orig)) orig = "归";
            string suffix = AmnestyArmySuffixes[UnityEngine.Random.Range(0, AmnestyArmySuffixes.Length)];
            string armyName = orig + suffix;
        long bandId = k.getID();
        long offererId = offerer.getID();
        long kingId = -1L; try { kingId = king.data.id; } catch { }
        // 招安同样先清理城与王国；在改籍/拆城前先结算流寇国库和城账，后续removeObject只认幂等重复。
        try { ZongFaZhiExt.Economy.FiscalContinuitySystem.PreSettleBeforeExternalCleanup(k); } catch { }

            // 0) 部众快照（先取——annal 文案里的「率众 N 人」以它为准；见下）—— 2026-12-21 修：不能只读 k.units！当年 TickBandit 里刚 Recruit 的人（joinKingdom
            //    置了 dirty、k.units 还没刷）会漏掉 → 留在已移除的流寇王国名下 → 之后 isAllowedToLookForEnemies /
            //    UnitLayer / 立族 / 复国 年度 全 NRE。直接扫全世界 alive 单位按 kingdom == k 取，保证不漏；以 mem.Count 为准。
            List<Actor> mem = new List<Actor>();
            try
            {
                List<Actor> allUnits = World.world.units.getSimpleList();
                for (int i = 0; i < allUnits.Count; i++)
                {
                    Actor a = allUnits[i];
                    if (a == null || a.data == null || a.asset == null) continue;
                    try { if (!a.isAlive() || a.asset.is_boat) continue; } catch { continue; }
                    if (a.kingdom != k) continue;
                    mem.Add(a);
                }
            }
            catch { }
            if (!mem.Contains(king)) mem.Add(king);
            members = mem.Count;

            // 1) 流寇本纪/实录（国除前写）：流寇末任本纪「受某招安，率众归顺，国除」
            try { Chinese_Name.debug.LineageLedger.AddAnnalEventForKingdom(k, year, "受" + targetName + "招安，率众归顺，国除。"); } catch { }
            AddAnnals(k, year, "受" + targetName + "招安，王" + kingName + "率众" + members + "人归顺，部众入籍" + cityName + "，编为" + armyName + "。");

            // 2) 清战事/仇怨/夺城目标（先摘 _seizeTargets，免得 ResolveRaid 又走建国）
            try { _seizeTargets.Remove(bandId); } catch { }
            try
            {
                List<long> ids = new List<long>();
                foreach (var r in _raids.Values) if (r != null && !r.resolved && r.banditKingdomId == bandId) ids.Add(r.id);
                for (int i = 0; i < ids.Count; i++) { BanditRaid r; if (_raids.TryGetValue(ids[i], out r)) ResolveRaid(r); }
            }
            catch { }
            try { ClearGrudge(k); } catch { }   // 清仇怨 + 退出所有战争

            // 3) 账本：流寇国除（endCause=Amnesty，归招安方）；国史/全史写「受某招安，部众归籍」
            try
            {
                Chinese_Name.debug.CountryRecord rec = Chinese_Name.debug.LineageLedger.RecordCountryEnded(
                    bandId, bandName, year, kingId, kingName, 0, 0, true, "受" + targetName + "招安，国除");
                if (rec != null)
                {
                    rec.endCause = "Amnesty";
                    rec.endRelatedKingdomId = offererId;
                    rec.endRelatedKingdomName = targetName;
                }
            }
            catch (Exception e) { ExtLog.Debug("Bandit.Amnesty ledger: " + e.Message); }


            // 5) 王先入籍（joinKingdom 再 joinCity，绕开 joinCity 对流寇的拦截）→ 建旁路军 → 余众入籍入军
            bool armyOk = false;
            try
            {
                try { if (king.kingdom != offerer) king.joinKingdom(offerer); } catch { }
                try { king.joinCity(city); } catch { }
                Army aux = null;
                try { aux = ZongFaZhiExt.Armies.AuxArmySystem.CreateAuxArmy(city, king, "招安"); } catch (Exception e) { ExtLog.Warn("Bandit.Amnesty aux: " + e.Message); }
                if (aux != null)
                {
                    armyOk = true;
                    try { aux.setName(armyName, true); aux.data.custom_name = true; } catch { }
                    try { Chinese_Name.lineage.ArmyHistoryService.ObserveRenamed(aux); } catch { }   // 军志账本军名 → 招安军号（建档时记的是自动名）   // custom_name → 王国改名/checkCity 不再把军号冲回「国-城-番号」
                    try { aux.data.set("ext1_aux_from", bandName); } catch { }
                    try { aux.data.set(ZongFaZhiExt.Armies.AuxArmySystem.KeyAuxStrength, mem.Count); } catch { }   // 招安时人数 = 年检基线
                    try { if (!king.isWarrior()) city.makeWarrior(king); } catch { }
                    // 2026-12-22 列传：受招安归顺（招安方名下）——放在成员 setArmy(aux) **之前**写，
                    //   好让 NoteArmyDeed 认出「这批是招安入军」而不再重复写从军（招安军后来补员的入军才有从军）。
                    try
                    {
                        for (int i = 0; i < mem.Count; i++)
                        {
                            Actor a = mem[i];
                            if (a == null || a.data == null) continue;
                            string tail = armyOk ? "，编为「" + armyName + "」" : "，入籍" + cityName;
                            string txt = ReferenceEquals(a, king)
                                ? "率众受" + targetName + "招安" + tail
                                : "随" + kingName + "受" + targetName + "招安" + tail;
                            ZongFaZhiExt.Chronicle.Ext1Chronicle.RecordDeed(a.data.id, a.name ?? "?", offerer, city, "amnesty", txt);
                        }
                    }
                    catch { }
                    for (int i = 0; i < mem.Count; i++)
                    {
                        Actor a = mem[i];
                        if (a == null || a.data == null || a == king) continue;
                        try { if (!a.isAlive()) continue; } catch { continue; }
                        try { if (a.kingdom != offerer) a.joinKingdom(offerer); } catch { }
                        try { a.joinCity(city); } catch { }
                        try { if (!a.isWarrior()) city.makeWarrior(a); } catch { }
                        try { a.setArmy(aux); } catch { }
                    }
                    // 2026-12-21 军志：旁路军绕过 ArmyManager.newArmy（ArmyHistoryPatch.after_new_army 不触发）→ 军志里成軍年/全程有據/初駐 全缺。
                    //   补 ObserveCreated（成軍年） + ObserveAffiliation（初駐 國/城）。
                    try { Chinese_Name.lineage.ArmyHistoryService.ObserveCreated(aux); } catch { }
                    try { Chinese_Name.lineage.ArmyHistoryService.ObserveAffiliation(aux); } catch { }
                    // 2026-12-21「过去的名称」：旧称 = 流寇贼号（招安前），今名 = 军号；清掉 setName 自动记下的「国-城-番号」垃圾记录。
                    try
                    {
                        List<NameEntry> pn = new List<NameEntry>();
                        pn.Add(new NameEntry(bandName, false, aux.data.color_id, aux.data.created_time));
                        pn.Add(new NameEntry(armyName, false, aux.data.color_id, aux.data.created_time));
                        aux.data.past_names = pn;
                    }
                    catch { }
                }
                else
                {
                    // 建旁路军失败兜底：部众至少入籍受降城，别随流寇国一起丢
                    for (int i = 0; i < mem.Count; i++)
                    {
                        Actor a = mem[i];
                        if (a == null || a.data == null || a == king) continue;
                        try { if (a.kingdom != offerer) a.joinKingdom(offerer); } catch { }
                        try { a.joinCity(city); } catch { }
                    }
                }
                // 5-b) 兜底清扫：全世界凡还挂在流寇王国名下的 alive 单位（k.units 漏网/当年新投）→ 一律改籍入城，能入军则入军
                try
                {
                    List<Actor> sweep = World.world.units.getSimpleList();
                    for (int i = 0; i < sweep.Count; i++)
                    {
                        Actor a = sweep[i];
                        if (a == null || a.data == null || a.asset == null) continue;
                        try { if (!a.isAlive() || a.asset.is_boat) continue; } catch { continue; }
                        if (a.kingdom != k) continue;
                        try { a.joinKingdom(offerer); } catch { }
                        try { if (a.city != city) a.joinCity(city); } catch { }
                        if (aux != null) { try { if (!a.isWarrior()) city.makeWarrior(a); a.setArmy(aux); } catch { } }
                    }
                    // 将死未消的（units_only_dying）也一并改籍，免得 updateDirtyUnits 对其 kingdom.preserveAlive() 踩已移除的流寇王国
                    List<Actor> dyingUnits = World.world.units.units_only_dying;
                    if (dyingUnits != null)
                    {
                        for (int i = 0; i < dyingUnits.Count; i++)
                        {
                            Actor a = dyingUnits[i];
                            if (a == null || a.data == null) continue;
                            if (a.kingdom != k) continue;
                            try { a.joinKingdom(offerer); } catch { }
                        }
                    }
                }
                catch { }
            }
            catch (Exception e) { ExtLog.Warn("Bandit.Amnesty move: " + e.Message); }

            // 6) 实录缓存（国除后国史仍可看）→ 拆营寨/据点 → 移除流寇王国（仿 Extinct）
            try
            {
                string ann = string.Empty; k.data.get(KeyAnnals, out ann, string.Empty);
                _deadAnnals[bandId] = ann;
                _deadNames[bandId] = bandName;
            }
            catch { }
            try
            {
                List<City> owned = new List<City>();
                try
                {
                    List<City> cs = k.cities;
                    if (cs != null)
                        for (int ci = 0; ci < cs.Count; ci++) { City c0 = cs[ci]; if (c0 != null && c0.data != null && c0.kingdom == k) owned.Add(c0); }
                }
                catch { }
                for (int ci = 0; ci < owned.Count; ci++)
                {
                    City c = owned[ci];
                    try
                    {
                        List<TileZone> zones = c.zones;
                        if (zones != null)
                        {
                            for (int zi = 0; zi < zones.Count; zi++)
                            {
                                TileZone z = zones[zi];
                                if (z == null || z.tiles == null) continue;
                                for (int ti = 0; ti < z.tiles.Length; ti++)
                                {
                                    WorldTile t = z.tiles[ti];
                                    if (t == null || !t.hasBuilding()) continue;
                                    try { t.building.startDestroyBuilding(); } catch { }
                                }
                            }
                        }
                    }
                    catch { }
                    // 2026-12-24：受招安已有本纪条，转入的城随国除不另发逐城「城废」条。
                    try { ZongFaZhiExt.Chronicle.CityPerishedChronicle.MarkRecorded(c); } catch { }
                try { World.world.cities.removeObject(c); } catch (Exception e) { ExtLog.Debug("Bandit.Amnesty city remove: " + e.Message); }
                ZongFaZhiExt.Cities.StrongholdSystem.RefreshSmoothCityBordersAfterRemoval();
                }
                try { k.data.set(KeyCamp, -1L); } catch { }
            }
            catch { }
            // 2026-12-22：removeObject → makeSurvivorsToNomads 会遍历 **陈旧** 的 k.units（改籍后还没刷新）→ 把已入籍入军的部众再
            //   removeFromPreviousFaction（解甲）+ joinKingdom(wild) → 招安军被清空、人进野人国。所以先清掉 k.units（所有人已在上方改籍）。
            try { k.units.Clear(); } catch { }
            try { World.world.kingdoms.removeObject(k); } catch (Exception e) { ExtLog.Debug("Bandit.Amnesty remove: " + e.Message); }
            // 2026-12-22：国除后立刻回收仍挂在旧流寇国上的单位（悬空 kingdom → isAllowedToLookForEnemies/UnitLayer/checkUnits NRE）
            try { int rh = ZongFaZhiExt.Armies.CentralArmySystem.RehomeDangling(); if (rh > 0) ExtLog.Info("CentralArmy: 招安国除后回收悬空单位 " + rh + " 人"); } catch { }

            // 7) 招安方本纪：X年，招安流寇「…」，王…率众N人来降，置…「…」
            try
            {
                Chinese_Name.debug.LineageLedger.AddAnnalEventForKingdom(offerer, year,
                    "招安流寇「" + bandName + "」，王" + kingName + "率众" + members + "人来降，置" + cityName + "「" + armyName + "」" + (armyOk ? "。" : "（未成军）。"));
            }
            catch { }

            AmnestyCount++;
            ExtLog.Info("Bandit: 招安 成 [" + bandName + "] ← " + targetName + "：王" + kingName + "率 " + members + " 人归顺，入籍 [" + cityName + "]，编为「" + armyName + "」（旁路军" + (armyOk ? "" : "未成") + "）；流寇国除。");
            try { WorldTip.showNowTop("招安：[" + bandName + "] 归顺 [" + targetName + "]，编为「" + armyName + "」", false); } catch { }
            return true;
        }
    }
}
