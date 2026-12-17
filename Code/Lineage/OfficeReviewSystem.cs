using System;
using System.Collections.Generic;
using Chinese_Name.utils;
using ZongFaZhiExt;
using ZongFaZhiExt.Cities;
using ZongFaZhiExt.Chronicle;
using ZongFaZhiExt.Economy;

namespace Chinese_Name.lineage
{
    /// <summary>
    /// 2026-12-18 官僚重构 P0/P1：太守 秩 / 评分选任（MagistrateService）/ 年度考课 / 迁转 / 流官·土官 / 俸禄。
    ///
    /// P0：秩（相对秩：当年人口四分位；首都 或 ≥q75 二千石 / ≥q25 千石 / 其余 六百石）；
    ///     考课（流官；人口35%+粮25%+金25%+安定15% → 甲≥8 乙≥0 丙≥−8 丁<−8）；仕年；OfficeDiag。
    /// P1：迁转 —— 连 2 丁 → 罢（3 年不叙）；任满 9 年 → 满任离任；甲（任满≥3 年）→ 迁（补更高秩空缺）；
    ///     丁 → 贬（补更低秩空缺）；开缺 → 按评分补选（MagistrateService.FillVacancy / MoveLeader）。
    ///     改土归流（直属+土官 → 按流官池重选）/ 削流为土。
    ///     俸禄真扣：太守 6/4/2 粮（二千石 +1 金）、都尉 4/3/2 粮；余粮 → 城金(留10) → 国库 → 欠俸（记 actor.data）。
    ///     史书：Ext1Chronicle.OfficePromote / Demote / Dismiss / TermEnd / Convert / Downgrade。
    /// </summary>
    internal static class OfficeReviewSystem
    {
        // ── city.data keys ──
        public const string KeyMagUid = "ext1_mag_uid";          // 现任太守 actor id（int）
        public const string KeyMagStart = "ext1_mag_start";      // 上任年
        public const string KeyMode = "ext1_office_mode";        // 0=流官 1=土官
        public const string KeyRank = "ext1_rank_tai";           // 1=二千石 2=千石 3=六百石
        public const string KeyKhPop = "ext1_kh_pop";
        public const string KeyKhFood = "ext1_kh_food";
        public const string KeyKhGold = "ext1_kh_gold";
        public const string KeyKhKingdom = "ext1_kh_kingdom";
        public const string KeyKhGrade = "ext1_kh_grade";
        public const string KeyKhYear = "ext1_kh_year";
        public const string KeyDingStreak = "ext1_kh_ding_streak";

        // ── actor.data keys ──
        public const string KeyYears = "ext1_office_years";      // 仕年
        public const string KeyYearsYear = "ext1_office_years_y";// 上次 +1 的年份（防同一年重复）
        public const string KeyGrade = "ext1_grade";             // 最近考课等第 1–4
        public const string KeyBarredUntil = "ext1_barred_until";// 罢免后禁叙至年
        public const string KeySalaryOwed = "ext1_salary_owed";  // 欠俸（折粮）

        // ── 迁转常量 ──
        public const int TENURE_PROMOTE_MIN = 3;   // 任满 3 年才谈迁
        public const int TENURE_MAX = 9;           // 任满 9 年必离任（3 年一考，9 年一迁）
        public const int DING_STREAK_BARRED = 2;   // 连 2 丁 → 罢
        public const int BARRED_YEARS = 3;         // 罢后 3 年不叙
        public const int RETURN_BAN_YEARS = 18;    // 2026-12-18：满任后 18 年内不得复任同城（否则满任→原地复任→9年一循环，本纪/列传刷重复）
        public const string KeyLastTermCity = "ext1_last_term_city";   // 最近满任的城（int）
        public const string KeyLastTermYear = "ext1_last_term_year";   // 最近满任年

        // ── 俸禄（按秩：1二千石 2千石 3六百石）──
        public static readonly int[] SALARY_GRAIN_TAI = { 0, 6, 4, 2 };
        public static readonly int[] SALARY_GOLD_TAI = { 0, 1, 0, 0 };
        public static readonly int[] SALARY_GRAIN_DU = { 0, 4, 3, 2 };
        public const int SALARY_GOLD_KEEP = 10;    // 城金留底（护工资线）
        public const bool PAY_MILITARY_OFFICER = true;

        private static bool _announced;

        // 去年结果（供验收/OfficeDiag）
        public static int LastPromoted, LastDemoted, LastDismissed, LastTermEnded, LastConverted, LastDowngraded;
        public static int LastSalaryGrainDue, LastSalaryGrainPaid, LastSalaryGoldDue, LastSalaryGoldPaid, LastSalaryOwed;

        private sealed class CityRec
        {
            public City city;
            public Actor leader;
            public Kingdom kingdom;
            public int rank;
            public int tenure;
            public int grade;
            public int streak;
            public bool direct;
        }

        public static void Annual()
        {
            if (!PatriarchalSystem.MagistrateTakeover) return;
            if (World.world == null || World.world.cities == null) return;
            List<City> cities = World.world.cities.list;
            if (cities == null || cities.Count == 0) return;

            int year = 0;
            try { year = Date.getCurrentYear(); } catch { year = 0; }
            if (!_announced)
            {
                _announced = true;
                ExtLog.Info("Office: 官僚重构 P0/P1 已启用 —— 评分选任（宗室+10）+ 汉制秩 + 流官土官 + 年度考课 + 迁转（3年考9年迁/丁贬/连2丁罢）+ 俸禄真扣");
            }

            LastPromoted = LastDemoted = LastDismissed = LastTermEnded = LastConverted = LastDowngraded = 0;
            LastSalaryGrainDue = LastSalaryGrainPaid = LastSalaryGoldDue = LastSalaryGoldPaid = LastSalaryOwed = 0;

            // 预扫人口 → 当年全国四分位（相对秩）
            int q25 = 0, q75 = 0; bool useQuantile = false;
            try
            {
                List<int> pops = new List<int>();
                for (int i = 0; i < cities.Count; i++)
                {
                    City pc = cities[i];
                    if (pc == null || pc.data == null) continue;
                    try { if (pc.isRekt() || !pc.isAlive()) continue; } catch { continue; }
                    Actor pl = null; try { if (pc.hasLeader()) pl = pc.leader; } catch { pl = null; }
                    if (pl == null || pl.data == null || pl.isRekt() || !pl.isAlive()) continue;
                    try { pops.Add(pc.getPopulationPeople()); } catch { }
                }
                if (pops.Count >= 8)
                {
                    pops.Sort();
                    q25 = pops[pops.Count / 4];
                    q75 = pops[(pops.Count * 3) / 4];
                    useQuantile = true;
                }
            }
            catch { useQuantile = false; }

            int total = 0, royal = 0, liu = 0, tu = 0, vacant = 0;
            int ga = 0, gb = 0, gc = 0, gd = 0, gn = 0;
            int r1 = 0, r2 = 0, r3 = 0;
            int tenSum = 0, tenMax = 0, tenN = 0;
            int logged = 0;
            List<CityRec> recs = new List<CityRec>();
            List<City> vacantCities = new List<City>();

            for (int i = 0; i < cities.Count; i++)
            {
                City city = cities[i];
                if (city == null || city.data == null) continue;
                try
                {
                    if (city.isRekt() || !city.isAlive()) continue;
                    // 2026-12-20：流寇营寨不设太守、不考课、不俸禄（跳过）
                    try { if (ZongFaZhiExt.States.StateKindSystem.GetCityKind(city) == ZongFaZhiExt.States.StateKind.BanditCamp) continue; } catch { }

                    Actor leader = null;
                    try { if (city.hasLeader()) leader = city.leader; } catch { leader = null; }
                    if (leader == null || leader.data == null || leader.isRekt() || !leader.isAlive())
                    {
                        vacant++;
                        vacantCities.Add(city);
                        continue;
                    }

                    Kingdom kingdom = city.kingdom;
                    if (kingdom == null || kingdom.data == null) continue;

                    total++;
                    int uid = (int)leader.data.id;
                    int kid = (int)kingdom.data.id;

                    int prevUid = -1;
                    try { city.data.get(KeyMagUid, out prevUid, -1); } catch { prevUid = -1; }
                    int startYear = year;
                    try { city.data.get(KeyMagStart, out startYear, year); } catch { startYear = year; }
                    bool isNew = (prevUid != uid || startYear <= 0 || startYear > year);
                    if (isNew)
                    {
                        startYear = year;
                        try { city.data.set(KeyMagUid, uid); } catch { }
                        try { city.data.set(KeyMagStart, startYear); } catch { }
                    }

                    // 档位 → 流官 / 土官
                    bool direct = true;
                    try { direct = CityNaturalization.GetTier(city) == CityTier.Direct; } catch { direct = true; }
                    int prevMode = -1;
                    try { city.data.get(KeyMode, out prevMode, -1); } catch { prevMode = -1; }
                    int mode = direct ? 0 : 1;

                    // 2026-12-18 P1：改土归流 / 削流为土（只在档位翻转当年做一次）
                    if (prevMode >= 0 && prevMode != mode && !isNew)
                    {
                        if (mode == 0)
                        {
                            // 改土归流：按流官池重选（剔除现任）；无候选 → 留任
                            string oldName = leader.getName();
                            long oldId = leader.data != null ? leader.data.id : -1L;
                            bool changed = false;
                            try { changed = MagistrateService.ReelectForDirect(city, year); } catch { changed = false; }
                            LastConverted++;
                            string newName = oldName;
                            if (changed)
                            {
                                try { if (city.hasLeader() && city.leader != null) newName = city.leader.getName(); } catch { }
                                leader = city.leader; uid = (int)leader.data.id;
                                startYear = year; isNew = true;
                                try { city.data.set(KeyMagUid, uid); } catch { }
                                try { city.data.set(KeyMagStart, startYear); } catch { }
                                try { city.data.set(KeyKhPop, -1); } catch { }
                                try { city.data.set(KeyKhFood, -1); } catch { }
                                try { city.data.set(KeyKhGold, -1); } catch { }
                                try { city.data.set(KeyKhKingdom, -1); } catch { }
                            }
                            ExtLog.Info($"Office: [{city.name}] 改土归流（藩属/羁縻→直属）—— {(changed ? "改派流官 " + newName + "，代土官 " + oldName : "土官 " + oldName + " 留任（无更优流官）")}");
                            try
                            {
                                long newId = changed && leader != null && leader.data != null ? leader.data.id : oldId;
                                Ext1Chronicle.OfficeConvert(kingdom, city, changed, oldId, oldName, newId, newName);
                            }
                            catch { }
                        }
                        else
                        {
                            LastDowngraded++;
                            string nm = leader.getName();
                            ExtLog.Info($"Office: [{city.name}] 削流为土（直属→藩属/羁縻）—— 仍任 {nm}，此后按土官（本城居民）选任");
                            try { Ext1Chronicle.OfficeDowngrade(kingdom, city, leader != null && leader.data != null ? leader.data.id : -1L, nm); } catch { }
                        }
                        try { city.data.set(KeyMode, mode); } catch { }
                    }
                    else
                    {
                        try { city.data.set(KeyMode, mode); } catch { }
                    }

                    // 出身：宗室？
                    long royalClan = 0L;
                    try { royalClan = kingdom.data.royal_clan_id; } catch { royalClan = 0L; }
                    bool isRoyal = false;
                    try
                    {
                        if (royalClan > 0L && leader.hasClan() && leader.clan != null && !leader.clan.isRekt())
                            isRoyal = leader.clan.getID() == royalClan;
                    }
                    catch { isRoyal = false; }
                    if (isRoyal) royal++;
                    if (direct) liu++; else tu++;

                    // 快照与考课
                    int pop = 0, food = 0, gold = 0;
                    try { pop = city.getPopulationPeople(); } catch { pop = 0; }
                    try { food = city.countFoodTotal(); } catch { food = 0; }
                    try { gold = city.getResourcesAmount("gold"); } catch { gold = 0; }

                    int pop0 = -1, food0 = -1, gold0 = -1, k0 = -1;
                    try { city.data.get(KeyKhPop, out pop0, -1); } catch { pop0 = -1; }
                    try { city.data.get(KeyKhFood, out food0, -1); } catch { food0 = -1; }
                    try { city.data.get(KeyKhGold, out gold0, -1); } catch { gold0 = -1; }
                    try { city.data.get(KeyKhKingdom, out k0, -1); } catch { k0 = -1; }

                    // 秩（按城；相对分位）
                    bool cap = false;
                    try { cap = city.isCapitalCity(); } catch { cap = false; }
                    int rank = OfficeReviewCore.RankByQuantile(pop, cap, q25, q75, useQuantile);
                    try { city.data.set(KeyRank, rank); } catch { }
                    if (rank == 1) r1++; else if (rank == 2) r2++; else r3++;

                    // 任期
                    int tenure = year - startYear;
                    if (tenure < 0) tenure = 0;
                    tenSum += tenure; tenN++;
                    if (tenure > tenMax) tenMax = tenure;

                    int grade = 0, streak = 0;
                    try { city.data.get(KeyDingStreak, out streak, 0); } catch { streak = 0; }

                    // 考课：只对流官；土官只更新快照
                    if (direct && !isNew && pop0 >= 0 && food0 >= 0 && gold0 >= 0 && k0 > 0)
                    {
                        bool stable = (k0 == kid);
                        double raw = OfficeReviewCore.Raw(pop0, pop, food0, food, gold0, gold, stable);
                        grade = OfficeReviewCore.GradeOf(raw);
                        try { city.data.set(KeyKhGrade, grade); } catch { }
                        try { city.data.set(KeyKhYear, year); } catch { }
                        try { leader.data.set(KeyGrade, grade); } catch { }
                        if (grade == 4) streak++; else streak = 0;
                        try { city.data.set(KeyDingStreak, streak); } catch { }
                        if (grade == 1) ga++; else if (grade == 2) gb++; else if (grade == 3) gc++; else gd++;

                        if ((grade == 1 || grade == 4) && logged < 8)
                        {
                            logged++;
                            ExtLog.Info($"考课: [{city.name}] 太守 {leader.getName()} {OfficeReviewCore.GradeName(grade)}（人口 {OfficeReviewCore.Rate(pop, pop0) * 100:+0.0;-0.0}% 粮 {OfficeReviewCore.Rate(food, food0) * 100:+0.0;-0.0}% 金 {OfficeReviewCore.Rate(gold, gold0) * 100:+0.0;-0.0}% 安定 {(stable ? "✓" : "×")} → {raw:+0.0;-0.0}；任期 {tenure} 年，{OfficeReviewCore.RankName(rank)}）");
                        }
                    }
                    else
                    {
                        gn++;
                    }

                    // 写快照
                    try
                    {
                        city.data.set(KeyKhPop, pop);
                        city.data.set(KeyKhFood, food);
                        city.data.set(KeyKhGold, gold);
                        city.data.set(KeyKhKingdom, kid);
                    }
                    catch { }

                    // 仕年 +1（同一年只 +1）
                    try
                    {
                        int sy = 0, syYear = -1;
                        leader.data.get(KeyYears, out sy, 0);
                        leader.data.get(KeyYearsYear, out syYear, -1);
                        if (syYear != year)
                        {
                            leader.data.set(KeyYears, sy + 1);
                            leader.data.set(KeyYearsYear, year);
                        }
                    }
                    catch { }

                    recs.Add(new CityRec
                    {
                        city = city, leader = leader, kingdom = kingdom,
                        rank = rank, tenure = tenure, grade = grade, streak = streak, direct = direct
                    });
                }
                catch (Exception e) { ExtLog.Debug("Office.Annual: " + e.Message); }
            }

            // ── 俸禄真扣（迁转之前，本年当值者领俸）──
            try
            {
                for (int i = 0; i < recs.Count; i++)
                {
                    try { PaySalary(recs[i]); } catch { }
                }
            }
            catch { }

            // ── 迁转（罢 / 满任 / 甲迁 / 丁贬 / 开缺补选）──
            try { Rotation(recs, vacantCities, year); }
            catch (Exception e) { ExtLog.Debug("Office.Rotation: " + e.Message); }

            double avgTen = tenN > 0 ? tenSum / (double)tenN : 0.0;
            int royalPct = total > 0 ? (int)Math.Round(100.0 * royal / total) : 0;
            int owedNow = 0;
            try
            {
                foreach (CityRec r in recs)
                {
                    int o = 0;
                    if (r.leader != null && r.leader.data != null) { try { r.leader.data.get(KeySalaryOwed, out o, 0); } catch { o = 0; } }
                    owedNow += o;
                }
            }
            catch { }
            ExtLog.Info($"OfficeDiag: {year} 年 —— 太守 {total}（宗室 {royal} / 非宗室 {total - royal}，宗室 {royalPct}%）；流官 {liu} / 土官 {tu}；考课 甲 {ga} 乙 {gb} 丙 {gc} 丁 {gd} 未考 {gn}；迁 {LastPromoted} 贬 {LastDemoted} 罢 {LastDismissed} 满任 {LastTermEnded} 改土归流 {LastConverted} 削流为土 {LastDowngraded}；秩 二千石 {r1} / 千石 {r2} / 六百石 {r3}；平均任期 {avgTen:0.0} 年、最长 {tenMax}；空缺 {vacant}；俸 应发 {LastSalaryGrainDue} 粮+{LastSalaryGoldDue} 金、实发 {LastSalaryGrainPaid} 粮+{LastSalaryGoldPaid} 金（欠 {LastSalaryOwed}，累计欠俸 {owedNow}）");
        }

        // ═══════════ 2026-12-18 P1：迁转 ═══════════

        private static void Rotation(List<CityRec> pRecs, List<City> pVacant, int pYear)
        {
            if (pRecs == null) return;
            List<City> vacancies = new List<City>();
            if (pVacant != null) vacancies.AddRange(pVacant);
            List<CityRec> promote = new List<CityRec>();
            List<CityRec> demote = new List<CityRec>();

            for (int i = 0; i < pRecs.Count; i++)
            {
                CityRec r = pRecs[i];
                if (r == null || !r.direct || r.leader == null || r.city == null) continue;
                if (r.grade == 0) continue;   // 未考（新官/土官）不迁转
                if (!StillLeader(r)) continue;

                if (r.grade == 4 && r.streak >= DING_STREAK_BARRED)
                {
                    Dismiss(r, pYear);
                    vacancies.Add(r.city);
                    continue;
                }
                if (r.tenure >= TENURE_MAX)
                {
                    TermEnd(r);
                    vacancies.Add(r.city);
                    continue;
                }
                if (r.grade == 1 && r.tenure >= TENURE_PROMOTE_MIN) promote.Add(r);
                else if (r.grade == 4) demote.Add(r);
            }

            vacancies.Sort(delegate (City a, City b) { return RankOfCity(a).CompareTo(RankOfCity(b)); });

            int guard = 0;
            while (vacancies.Count > 0 && guard++ < 80)
            {
                City v = vacancies[0];
                vacancies.RemoveAt(0);
                if (v == null || v.data == null || v.isRekt()) continue;
                bool has = false;
                try { has = v.hasLeader(); } catch { has = false; }
                if (has) continue;
                int vr = RankOfCity(v);

                // ① 甲等迁：从「秩更低（数字更大）」的城 → 补更高秩空缺
                CityRec bestP = null;
                for (int i = 0; i < promote.Count; i++)
                {
                    CityRec p = promote[i];
                    if (!StillLeader(p) || p.rank <= vr) continue;
                    if (bestP == null || p.tenure > bestP.tenure || (p.tenure == bestP.tenure && p.rank > bestP.rank)) bestP = p;
                }
                if (bestP != null)
                {
                    string fromName = bestP.city.name;
                    string nm = bestP.leader.getName();
                    if (MagistrateService.MoveLeader(bestP.city, v, pYear))
                    {
                        promote.Remove(bestP);
                        LastPromoted++;
                        ExtLog.Info($"迁转: [{fromName}] 太守 {nm} 甲等考满（{bestP.tenure} 年）→ 迁 {v.name}（{OfficeReviewCore.RankName(vr)}）");
                        try { Ext1Chronicle.OfficePromote(bestP.kingdom, v, bestP.leader != null && bestP.leader.data != null ? bestP.leader.data.id : -1L, nm, fromName); } catch { }
                        vacancies.Add(bestP.city);
                        continue;
                    }
                }

                // ② 丁等贬：从更高秩城 → 补更低秩空缺（空缺本身须较低秩）
                if (vr >= 2)
                {
                    CityRec bestD = null;
                    for (int i = 0; i < demote.Count; i++)
                    {
                        CityRec d = demote[i];
                        if (!StillLeader(d) || d.rank >= vr) continue;
                        if (bestD == null || d.rank < bestD.rank) bestD = d;
                    }
                    if (bestD != null)
                    {
                        string fromName = bestD.city.name;
                        string nm = bestD.leader.getName();
                        if (MagistrateService.MoveLeader(bestD.city, v, pYear))
                        {
                            demote.Remove(bestD);
                            LastDemoted++;
                            ExtLog.Info($"迁转: [{fromName}] 太守 {nm} 丁等 → 贬 {v.name}（{OfficeReviewCore.RankName(vr)}）");
                            try { Ext1Chronicle.OfficeDemote(bestD.kingdom, v, bestD.leader != null && bestD.leader.data != null ? bestD.leader.data.id : -1L, nm, fromName); } catch { }
                            vacancies.Add(bestD.city);
                            continue;
                        }
                    }
                }

                // ③ 普通补选（评分）
                try { MagistrateService.FillVacancy(v, pYear); } catch { }
            }
        }

        private static bool StillLeader(CityRec p)
        {
            try { return p != null && p.city != null && p.city.hasLeader() && ReferenceEquals(p.city.leader, p.leader); }
            catch { return false; }
        }

        private static int RankOfCity(City pCity)
        {
            try
            {
                int r = 3;
                if (pCity != null && pCity.data != null) pCity.data.get(KeyRank, out r, 3);
                if (r < 1 || r > 3) r = 3;
                return r;
            }
            catch { return 3; }
        }

        private static void Dismiss(CityRec p, int pYear)
        {
            if (p == null || p.city == null) return;
            string nm = p.leader != null ? p.leader.getName() : "?";
            try { p.city.removeLeader(); } catch { }
            try
            {
                if (p.leader != null && p.leader.data != null)
                {
                    p.leader.data.set(KeyBarredUntil, pYear + BARRED_YEARS);
                    p.leader.data.set(KeyDingStreak, 0);
                }
            }
            catch { }
            LastDismissed++;
            ExtLog.Info($"迁转: [{p.city.name}] 罢免 太守 {nm}（连 {DING_STREAK_BARRED} 丁；{pYear + BARRED_YEARS} 年前不叙）");
            try { Ext1Chronicle.OfficeDismiss(p.kingdom, p.city, p.leader != null && p.leader.data != null ? p.leader.data.id : -1L, nm, $"连{DING_STREAK_BARRED}年考课居丁"); } catch { }
        }

        private static void TermEnd(CityRec p)
        {
            if (p == null || p.city == null) return;
            string nm = p.leader != null ? p.leader.getName() : "?";
            try { p.city.removeLeader(); } catch { }
            try
            {
                if (p.leader != null && p.leader.data != null)
                {
                    p.leader.data.set(KeyLastTermCity, (int)p.city.data.id);
                    p.leader.data.set(KeyLastTermYear, Date.getCurrentYear());
                }
            }
            catch { }
            LastTermEnded++;
            ExtLog.Info($"迁转: [{p.city.name}] 满任 太守 {nm}（任 {p.tenure} 年，考课 {OfficeReviewCore.GradeName(p.grade)}）");
            try { Ext1Chronicle.OfficeTermEnd(p.kingdom, p.city, p.leader != null && p.leader.data != null ? p.leader.data.id : -1L, nm); } catch { }
        }

        // ═══════════ 2026-12-18 P1：俸禄真扣 ═══════════

        private static void PaySalary(CityRec r)
        {
            if (r == null || r.city == null || r.kingdom == null) return;
            int rank = r.rank; if (rank < 1 || rank > 3) rank = 3;
            Actor tai = r.leader;
            PayOne(r.city, r.kingdom, tai, SALARY_GRAIN_TAI[rank], SALARY_GOLD_TAI[rank]);
            if (PAY_MILITARY_OFFICER)
            {
                Actor du = null;
                try { Army ar = r.city.army; if (ar != null) du = ar.getCaptain(); } catch { du = null; }
                if (du != null && du.data != null && !du.isRekt() && du.isAlive() && !ReferenceEquals(du, tai))
                    PayOne(r.city, r.kingdom, du, SALARY_GRAIN_DU[rank], 0);
            }
        }

        private static void PayOne(City pCity, Kingdom pK, Actor pActor, int pGrainNeed, int pGoldNeed)
        {
            if (pActor == null || pActor.data == null) return;
            if (pGrainNeed <= 0 && pGoldNeed <= 0) return;
            LastSalaryGrainDue += pGrainNeed; LastSalaryGoldDue += pGoldNeed;

            int grainGot = 0;
            if (pGrainNeed > 0)
            {
                int pop = 0, stock = 0;
                try { pop = pCity.getPopulationPeople(); } catch { pop = 0; }
                try { stock = pCity.countFoodTotal(); } catch { stock = 0; }
                int reserve = (int)Math.Ceiling(pop * 1.0);
                int avail = stock - reserve;
                if (avail > 0) grainGot = TakeCityFood(pCity, Math.Min(avail, pGrainNeed));
            }

            int goldNeed = pGoldNeed + (pGrainNeed - grainGot);
            int goldGot = 0;
            if (goldNeed > 0)
            {
                int before = 0;
                try { before = pCity.getResourcesAmount("gold"); } catch { before = 0; }
                int fromCity = Math.Min(Math.Max(0, before - SALARY_GOLD_KEEP), goldNeed);
                if (fromCity > 0)
                {
                    try { pCity.takeResource("gold", fromCity); } catch { fromCity = 0; }
                    int after = 0; try { after = pCity.getResourcesAmount("gold"); } catch { after = before; }
                    int moved = before - after; if (moved < fromCity) fromCity = moved; if (fromCity < 0) fromCity = 0;
                    goldGot += fromCity;
                }
                int rem = goldNeed - goldGot;
                if (rem > 0 && pK != null)
                {
                    int t = 0; try { t = EconomySystem.TakeTreasury(pK, rem); } catch { t = 0; }
                    if (t > 0) goldGot += t;
                }
            }

            LastSalaryGrainPaid += grainGot; LastSalaryGoldPaid += goldGot;
            int unpaid = (pGrainNeed - grainGot) + (pGoldNeed) - goldGot;
            if (unpaid < 0) unpaid = 0;
            if (unpaid > 0)
            {
                LastSalaryOwed += unpaid;
                try
                {
                    int owed = 0; pActor.data.get(KeySalaryOwed, out owed, 0);
                    pActor.data.set(KeySalaryOwed, owed + unpaid);
                }
                catch { }
            }
        }

        /// <summary>从单城余粮扣粮（wheat→meat→fish→bread），最多 pMax；返回实扣。</summary>
        private static int TakeCityFood(City c, int pMax)
        {
            if (c == null || pMax <= 0) return 0;
            int budget = pMax, taken = 0;
            string[] foods = { "wheat", "meat", "fish", "bread" };
            for (int j = 0; j < foods.Length && budget > 0; j++)
            {
                int have = 0; try { have = c.getResourcesAmount(foods[j]); } catch { have = 0; }
                if (have <= 0) continue;
                int take = Math.Min(have, budget);
                if (take <= 0) continue;
                try { c.takeResource(foods[j], take); } catch { continue; }
                budget -= take; taken += take;
            }
            return taken;
        }
    }
}
