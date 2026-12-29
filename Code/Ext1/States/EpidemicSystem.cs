using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 2026-12-24 用户拍板的温和周期瘟疫（接替原版每秒无上限传播/伤害）：
    ///   · 基准间隔15–25年一波；战争中每年提前1年、饥荒每年提前2年、鼠疫法律每年提前1年，直到该年爆发。
    ///   · 每波针对所有文明城（所有智慧种族、所有年龄，不做老弱保护）：最终罹患率20–30%，分3年完成。
    ///   · 染疫者持续1–3年，每例预定7%病死；康复者获得10–15年免疫，到期可再染。
    ///   · 沿用原版 plague 特质作携带/图标；禁掉原版 plagueEffect/contagiousEffect/tickPlagueInfection 的每秒传播与伤害。
    ///   · 老死门槛另在 LifespanRuleCore.NaturalLifespan 扣掉原版 plague 的 -30，所以本病不会立刻把人判成老死。
    ///   · 疫情期、免疫、是否疫死均写 actor.data；下次疫情年写所有 city.data（城市新建时从现存城市抄）。
    ///   · 日志：Epidemic: 新一波/提前；EpidemicDiag: 每年在病、新染、康复、疫死、下波年。
    /// </summary>
    internal static class EpidemicSystem
    {
        public const bool Enabled = true;
        private const string KeyDueYear = "ext1_epi_due_year";
        private const string KeyWillDie = "ext1_epi_will_die";
        private const string KeyImmuneUntil = "ext1_epi_immune_until";
        private const string KeyWaveRemain = "ext1_epi_wave_remain";
        private const string KeyWaveQuota = "ext1_epi_wave_quota";
        private const string KeyWaveEnd = "ext1_epi_wave_end";
        private const string KeyNextWave = "ext1_epi_next_wave";
        private const string KeyLastWave = "ext1_epi_last_wave";

        private const int GapMin = 15;
        private const int GapMax = 25;          // 含端点
        private const int MinCityPopulation = 10;
        private const int WaveYears = 3;
        private const int IllnessMaxYears = 3;   // 与 RollDuration 的 1–3 年一致；末批感染最迟再拖3年才康复/死亡
        private const int ImmunityMin = 10;
        private const int ImmunityMax = 15;
        private const int MinEarlyGap = 10;      // 即使连年战乱/饥荒，最早也在上一波后第10年，不压成逐年常疫
        private const float AttackMin = 0.20f;
        private const float AttackMax = 0.30f;
        private const float CaseFatality = 0.07f;

        private static MethodInfo _hitFull;
        private static bool _installed;
        private static int _lastYear = int.MinValue;
        private static int _newInfections;
        private static int _activeAtTick;
        private static int _recoveries;
        private static int _deaths;
        private static int _lastWavesStarted;
        private static int _nextDue;
        private static int _lastWaveYear;

        public static int TotalWaves, TotalInfections, TotalRecoveries, TotalDeaths;

        public static void Reset()
        {
            _lastYear = int.MinValue;
            _nextDue = 0;
            _lastWaveYear = 0;
            _newInfections = _activeAtTick = _recoveries = _deaths = _lastWavesStarted = 0;
            TotalWaves = TotalInfections = TotalRecoveries = TotalDeaths = 0;
        }

        public static void Install(Harmony pHarmony)
        {
            if (!Enabled || pHarmony == null || _installed) return;
            _hitFull = AccessTools.Method(typeof(Actor), "getHitFullHealth", new[] { typeof(AttackType) });

            TryPatch(pHarmony, "plagueEffect", nameof(SkipPlagueEffect),
                new[] { typeof(BaseSimObject), typeof(WorldTile) },
                "Epidemic: 已挂 ActionLibrary.plagueEffect（停用原版每秒伤害/传播，改年度病程）");
            TryPatch(pHarmony, "contagiousEffect", nameof(SkipContagiousEffect),
                new[] { typeof(BaseSimObject), typeof(WorldTile) },
                "Epidemic: 已挂 ActionLibrary.contagiousEffect（鼠疫法律只作为年度提前风险）");
            TryPatch(pHarmony, "tickPlagueInfection", nameof(SkipTickInfection),
                new[] { typeof(Actor) },
                "Epidemic: 已挂 ActionLibrary.tickPlagueInfection（封死原版即时传播入口）");
            _installed = true;
        }

        private static void TryPatch(Harmony pHarmony, string pMethod, string pPrefix, Type[] pArgs, string pLog)
        {
            try
            {
                MethodInfo target = AccessTools.Method(typeof(ActionLibrary), pMethod, pArgs);
                if (target == null) { ExtLog.Warn("Epidemic: 未找到 ActionLibrary." + pMethod); return; }
                pHarmony.Patch(target, prefix: new HarmonyMethod(typeof(EpidemicSystem), pPrefix));
                ExtLog.Info(pLog);
            }
            catch (Exception e) { ExtLog.Warn("Epidemic: " + pMethod + " 挂载失败 " + e.Message); }
        }

        private static bool SkipPlagueEffect(ref bool __result)
        {
            if (!Enabled) return true;
            __result = true;
            return false;
        }

        private static bool SkipContagiousEffect(ref bool __result)
        {
            if (!Enabled) return true;
            __result = true;
            return false;
        }

        private static bool SkipTickInfection()
        {
            return !Enabled;
        }

        // ═══════════ 年度入口（由 MoneyDiplomacySystem.Tick 每年调一次） ═══════════

        public static void Tick(int pYear)
        {
            if (!Enabled || pYear <= 0) return;
            try
            {
                if (World.world == null || World.world.cities == null || World.world.units == null) return;
                if (pYear == _lastYear) return;
                if (pYear < _lastYear) Reset();
                _lastYear = pYear;
                _newInfections = _activeAtTick = _recoveries = _deaths = _lastWavesStarted = 0;

                int due = ReadOrInitDue(pYear);
                if (pYear < due)
                {
                    AccelDue(pYear, due);
                    due = ReadOrInitDue(pYear);
                }
                if (due <= pYear)
                {
                    StartWave(pYear);
                    due = ReadOrInitDue(pYear);
                }

                AdvanceInfected(pYear);
                EnsureLocalWaves(pYear);          // 原版 Plague 能力等外源播下的病例，也要形成同规则的本地疫情
                AdvanceCityWaves(pYear);

                ExtLog.Info($"EpidemicDiag: {pYear} 年 —— 在病 {_activeAtTick}（本年新染 {_newInfections}）；康复 {_recoveries}；疫死 {_deaths}；累计波 {TotalWaves} / 染 {TotalInfections} / 康复 {TotalRecoveries} / 疫死 {TotalDeaths}；下次基准 {due} 年");
            }
            catch (Exception e) { ExtLog.Warn("Epidemic.Tick: " + e); }
        }

        private static int RollGap()
        {
            return UnityEngine.Random.Range(GapMin, GapMax + 1);
        }

        private static int RollDuration()
        {
            return UnityEngine.Random.Range(1, 4);       // 1–3 年
        }

        private static int RollImmunity()
        {
            return UnityEngine.Random.Range(ImmunityMin, ImmunityMax + 1);
        }

        // ═══════════ 疫情日期的存储与战争/饥饿提前 ═══════════

        private static int ReadOrInitDue(int pYear)
        {
            List<City> cities = World.world.cities.list;
            int due = 0;
            if (_nextDue > 0) due = _nextDue;
            int lastWave = _lastWaveYear;
            if (cities != null)
            {
                for (int i = 0; i < cities.Count; i++)
                {
                    City c = cities[i];
                    if (c == null || c.data == null) continue;
                    int d = 0; try { c.data.get(KeyNextWave, out d, 0); } catch { d = 0; }
                    if (due <= 0 && d > due) due = d;
                    int lw = 0; try { c.data.get(KeyLastWave, out lw, 0); } catch { lw = 0; }
                    if (lw > lastWave) lastWave = lw;
                }
            }
            _lastWaveYear = lastWave;
            if (due > 0)
            {
                // 新建城市/缺键城市同步到同一周期；取最大避免旧城被新城的0拖回去
                _nextDue = due;
                WriteAllDue(cities, due);
                return due;
            }
            int fresh = pYear + RollGap();
            _nextDue = fresh;
            WriteAllDue(cities, fresh);
            ExtLog.Info($"Epidemic: {pYear} 年建立基准疫情周期，下次 {fresh} 年（正常间隔 {GapMin}–{GapMax} 年）");
            return fresh;
        }

        private static void WriteAllDue(List<City> cities, int pDue)
        {
            _nextDue = pDue;
            if (cities == null) return;
            for (int i = 0; i < cities.Count; i++)
            {
                City c = cities[i];
                if (c == null || c.data == null) continue;
                try { c.data.set(KeyNextWave, pDue); } catch { }
            }
        }

        private static void AccelDue(int pYear, int pDue)
        {
            bool war = false, hunger = false, rats = false;
            try
            {
                IEnumerable<War> ws = World.world.wars.getActiveWars();
                if (ws != null)
                    foreach (War w in ws)
                    {
                        if (w == null) continue;
                        bool ended = true; try { ended = w.hasEnded(); } catch { }
                        bool total = false; try { total = w.isTotalWar(); } catch { }
                        if (!ended && !total) { war = true; break; }
                    }
            }
            catch { }
            try
            {
                List<City> cs = World.world.cities.list;
                if (cs != null)
                    for (int i = 0; i < cs.Count && !hunger; i++)
                    {
                        City c = cs[i];
                        if (c == null || c.data == null || !c.isAlive() || c.units == null) continue;
                        int pop = 0, starving = 0;
                        for (int j = 0; j < c.units.Count; j++)
                        {
                            Actor a = c.units[j];
                            if (a == null || a.data == null || !a.isAlive()) continue;
                            pop++;
                            try { if (a.isStarving()) starving++; } catch { }
                        }
                        if (starving >= 5 && starving * 5 >= pop) { hunger = true; break; }
                    }
            }
            catch { }
            try { rats = WorldLawLibrary.world_law_rat_plague.isEnabled(); } catch { rats = false; }

            int delta = (war ? 1 : 0) + (hunger ? 2 : 0) + (rats ? 1 : 0);
            if (delta <= 0) return;
            // 正常15–25年；战乱/饥荒可提前，但保留最短10年间隔，避免连年烽火时被压成6–8年一爆。
            int floor = Math.Max(pYear, _lastWaveYear > 0 ? _lastWaveYear + MinEarlyGap : pYear);
            int next = Math.Max(floor, pDue - delta);
            if (next == pDue) return;
            WriteAllDue(World.world.cities.list, next);
            ExtLog.Info($"Epidemic: {pYear} 年 战争{(war ? "有" : "无")} / 饥荒{(hunger ? "有" : "无")} / 鼠疫法{(rats ? "开" : "关")} → 下次疫情基准 {pDue} 提前到 {next} 年");
        }

        // ═══════════ 新一波：所有文明城市，3年分批染病 ═══════════

        private static void StartWave(int pYear)
        {
            int next = pYear + RollGap();
            _lastWaveYear = pYear;
            WriteAllDue(World.world.cities.list, next);

            int hitCities = 0, target = 0;
            List<City> cs = World.world.cities.list;
            if (cs != null)
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c.data == null || !c.isAlive()) continue;
                    int pop = 0; try { pop = c.getPopulationPeople(); } catch { pop = 0; }
                    if (pop < MinCityPopulation) continue;
                    float rate = UnityEngine.Random.Range(AttackMin, AttackMax);
                    int want = Math.Max(1, (int)Math.Round(pop * rate));
                    if (want > pop) want = pop;
                    int quota = Math.Max(1, (want + WaveYears - 1) / WaveYears);
                    try
                    {
                        c.data.set(KeyWaveRemain, want);
                        c.data.set(KeyWaveQuota, quota);
                        c.data.set(KeyWaveEnd, pYear + WaveYears - 1 + IllnessMaxYears);
                    }
                    catch { continue; }
                    hitCities++; target += want;
                }
            TotalWaves++; _lastWavesStarted = hitCities;
            try
            {
                List<City> allCities = World.world.cities.list;
                if (allCities != null)
                    for (int k = 0; k < allCities.Count; k++)
                    {
                        City cc = allCities[k];
                        if (cc != null && cc.data != null) cc.data.set(KeyLastWave, pYear);
                    }
            }
            catch { }
            ExtLog.Info($"Epidemic: {pYear} 年新一波大疫：文明城 {hitCities} 座，计划罹患约 {target} 人（各城20–30%，3年分批），每例预定病死7%，康复免疫10–15年；下次基准 {next} 年");
        }

        private static void AdvanceCityWaves(int pYear)
        {
            List<City> cs = World.world.cities.list;
            if (cs == null) return;
            for (int i = 0; i < cs.Count; i++)
            {
                City c = cs[i];
                if (c == null || c.data == null || !c.isAlive()) continue;
                int remain = 0; try { c.data.get(KeyWaveRemain, out remain, 0); } catch { remain = 0; }
                if (remain <= 0) continue;
                int end = 0; try { c.data.get(KeyWaveEnd, out end, 0); } catch { end = 0; }
                if (end > 0 && pYear > end) { try { c.data.set(KeyWaveRemain, 0); } catch { } continue; }
                int quota = 0; try { c.data.get(KeyWaveQuota, out quota, 1); } catch { quota = 1; }
                int want = Math.Min(remain, Math.Max(1, quota));
                int done = InfectCohort(c, want, pYear);
                _newInfections += done; TotalInfections += done;
                try { c.data.set(KeyWaveRemain, Math.Max(0, remain - want)); } catch { }
            }
        }

        /// <summary>非周期入口：上帝 Plague 投放/带病者迁入后，下一年把其所在城纳入同一年度疫情规则。</summary>
        private static void EnsureLocalWaves(int pYear)
        {
            List<City> cs = World.world.cities.list;
            if (cs == null) return;
            int started = 0;
            for (int i = 0; i < cs.Count; i++)
            {
                City c = cs[i];
                if (c == null || c.data == null || !c.isAlive() || c.units == null) continue;
                int remain = 0; try { c.data.get(KeyWaveRemain, out remain, 0); } catch { remain = 0; }
                if (remain > 0) continue;
                int end = 0; try { c.data.get(KeyWaveEnd, out end, 0); } catch { end = 0; }
                if (end >= pYear) continue;
                bool hasInfected = false;
                for (int j = 0; j < c.units.Count; j++)
                {
                    Actor a = c.units[j];
                    if (a != null && a.data != null && a.isAlive())
                    {
                        try { if (a.hasTrait("plague")) { hasInfected = true; break; } } catch { }
                    }
                }
                if (!hasInfected) continue;
                int pop = 0; try { pop = c.getPopulationPeople(); } catch { pop = 0; }
                if (pop < MinCityPopulation) continue;
                float rate = UnityEngine.Random.Range(AttackMin, AttackMax);
                int want = Math.Max(1, (int)Math.Round(pop * rate));
                if (want > pop) want = pop;
                int quota = Math.Max(1, (want + WaveYears - 1) / WaveYears);
                try
                {
                    c.data.set(KeyWaveRemain, want);
                    c.data.set(KeyWaveQuota, quota);
                    c.data.set(KeyWaveEnd, pYear + WaveYears - 1 + IllnessMaxYears);
                    started++;
                    ExtLog.Info($"Epidemic: {pYear} 年 [{c.name}] 检出外源疫病 → 本地疫情启动（目标约 {want} 人，年度分批，同规则）");
                }
                catch { }
            }
            TotalWaves += started;   // 同一年多个城各自成波，按城计，而非按年份只记1
        }

        private static int InfectCohort(City pCity, int pWant, int pYear)
        {
            if (pCity == null || pWant <= 0 || pCity.units == null) return 0;
            List<Actor> cand = new List<Actor>();
            for (int i = 0; i < pCity.units.Count; i++)
            {
                Actor a = pCity.units[i];
                if (a == null || a.data == null || !a.isAlive()) continue;
                try
                {
                    if (a.hasTrait("plague") || a.hasTrait("immortal") || a.hasTrait("immune")) continue;
                    int until = 0; a.data.get(KeyImmuneUntil, out until, 0);
                    if (until > pYear) continue;
                    cand.Add(a);
                }
                catch { }
            }
            int n = Math.Min(pWant, cand.Count);
            int infected = 0;
            for (int i = 0; i < n; i++)
            {
                int j = UnityEngine.Random.Range(i, cand.Count);
                Actor tmp = cand[i]; cand[i] = cand[j]; cand[j] = tmp;
                Actor a = cand[i];
                try
                {
                    if (!a.addTrait("plague")) continue;
                    a.data.set(KeyDueYear, pYear + RollDuration());
                    bool dies = Randy.randomChance(CaseFatality);
                    a.data.set(KeyWillDie, dies ? 1 : 0);
                    infected++;
                }
                catch (Exception e) { ExtLog.Debug("Epidemic.infect: " + e.Message); }
            }
            return infected;
        }

        // ═══════════ 染病者：1–3 年后康复或疫死；接管任何来源的 plague 特质 ═══════════

        private static void AdvanceInfected(int pYear)
        {
            List<Actor> all = World.world.units.getSimpleList();
            if (all == null) return;
            List<Actor> snapshot = new List<Actor>(all);
            for (int i = 0; i < snapshot.Count; i++)
            {
                Actor a = snapshot[i];
                if (a == null || a.data == null || !a.isAlive()) continue;
                bool infected = false;
                try { infected = a.hasTrait("plague"); } catch { infected = false; }
                if (!infected) continue;
                _activeAtTick++;
                try
                {
                    int due = 0; a.data.get(KeyDueYear, out due, 0);
                    if (due <= 0)
                    {
                        due = pYear + RollDuration();
                        a.data.set(KeyDueYear, due);
                    }
                    int willDie = -1; a.data.get(KeyWillDie, out willDie, -1);
                    if (willDie < 0)
                    {
                        willDie = Randy.randomChance(CaseFatality) ? 1 : 0;
                        a.data.set(KeyWillDie, willDie);
                    }
                    if (pYear < due) continue;

                    if (willDie == 1)
                    {
                        bool dead = KillByPlague(a);
                        if (dead) { _deaths++; TotalDeaths++; continue; }
                        // 若原版清理/保护导致杀不死，仍结束病程，避免永远携带
                    }
                    try { a.removeTrait("plague"); } catch { }
                    int until = pYear + RollImmunity();
                    try { a.data.set(KeyImmuneUntil, until); } catch { }
                    _recoveries++; TotalRecoveries++;
                }
                catch (Exception e) { ExtLog.Debug("Epidemic.progress: " + e.Message); }
            }
        }

        private static bool KillByPlague(Actor pActor)
        {
            try
            {
                if (_hitFull == null)
                    _hitFull = AccessTools.Method(typeof(Actor), "getHitFullHealth", new[] { typeof(AttackType) });
                if (_hitFull == null) return false;
                _hitFull.Invoke(pActor, new object[] { AttackType.Plague });
                // Actor.getHit 并不当场置 _alive=false：扣空血后先入 batch.c_check_deaths，批处理才真正 die。
                // 因此必须看 hasHealth()（或下一年 isAlive），否则会把已排队的疫死者误记成康复并提前摘掉特质。
                return !pActor.isAlive() || !pActor.hasHealth();
            }
            catch (Exception e) { ExtLog.Debug("Epidemic.kill: " + e.Message); return false; }
        }
    }
}
