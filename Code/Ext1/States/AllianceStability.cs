using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.Economy;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 联盟稳定度（2026-12-16 用户需求）：让「只增不减的强制大联盟」会衰减、会分裂。
    ///
    /// 背景（223 年那局复盘）：
    ///   · 原版 forceAlliance 建的是 Forced 型联盟；本体 AllianceReviewService 只复议 normal 型
    ///     → 强制大联盟永久不散（8–9 国抱团 → 8 打 1 → 3 年速和 → 世界静止）。
    ///   · 本系统覆盖**所有联盟**：稳定度 0–100，每年结算一次，越低越可能退盟/瓦解。
    ///
    /// 因素（「国家越多越不稳定」为核心）：
    ///   成员数 −7×(N−2) 封顶 −56；共同敌人 +8 / 无敌 −3；霸权（首位度 ≥55% +5，<30% −6）；
    ///   成员间好感（<0 −8，<20 −3，≥50 +3）；文化/宗教/种族异质（每项 −2，全同 +4）；
    ///   政体混杂（商业×农/游 −3，游×农 −3，全商业 +3）；历史恩怨（近 50 年交战每对 −2，最多 −8）；
    ///   经济纽带（成员间年赠礼/援助 ≥4 次 +3，无往来 −2）；殖民强绑（离心 ≥8 −4，新殖民地 ≤3 年 −2）；
    ///   王权动荡（成员近 2 年换王 −4，最多 −8）；联盟年龄（≤3 年 −3，>20 年 +2）；
    ///   厌战（连续作战 ≥5 年 −4）；经济萧条（平均繁荣 <30 −3，≥50 +2）；强制型每年 −2。
    ///   Δ 每年封顶 ±25。
    ///
    /// 后果：≥70 稳固；50–69 常态；30–49 动摇（每年 p=(50−稳定)/50×0.30 走 1 国）；
    ///       10–29 濒临破裂（p=0.25+(30−稳定)/30×0.25，1–2 国）；<10 瓦解（解散）。
    ///       退盟：与其余成员好感 −15；稳定 +8；剩 ≤1 国解散；战争中使用安全退出（不走 War.leaveWar）。
    /// </summary>
    internal static class AllianceStability
    {
        public static bool Enabled = true;

        // ── 存档/数据键（alliance.data）──
        public const string KeyStab = "ext1_ally_stab";
        public const string KeyWarYears = "ext1_ally_war_years";

        // ── 参数 ──
        public const int INIT_NORMAL = 60;
        public const int INIT_FORCED = 55;
        public const int FORCED_DECAY = -2;
        public const int MEMBER_PENALTY_PER = -7;
        public const int MEMBER_PENALTY_CAP = -56;
        public const int WAR_BONUS = 8;
        public const int PEACE_PENALTY = -3;
        public const int HEGEMON_BONUS = 5;
        public const int NO_LEADER_PENALTY = -6;
        public const int OPINION_LOW = -8;
        public const int OPINION_MID = -3;
        public const int OPINION_HIGH = 3;
        public const int CULTURE_UNIFORM = 4;
        public const int CULTURE_HET_PER = -2;
        public const int CULTURE_HET_CAP = -6;
        public const int REGIME_MIXED = -3;
        public const int REGIME_ALL_COMMERCIAL = 3;
        public const int GRUDGE_PER = -2;
        public const int GRUDGE_CAP = -8;
        public const int TIE_BONUS = 3;
        public const int NO_TIE_PENALTY = -2;
        public const int COLONY_UNREST = -4;
        public const int COLONY_NEW = -2;
        public const int UNREST_KING = -4;
        public const int UNREST_KING_CAP = -8;
        public const int AGE_YOUNG = -3;
        public const int AGE_OLD = 2;
        public const int WAR_WARY = -4;
        public const int PROSPERITY_LOW = -3;
        public const int PROSPERITY_HIGH = 2;
        public const int MAX_DELTA = 25;
        public const int LEFT_STAB_BONUS = 8;
        public const int LEFT_OPINION = -15;

        // ── 统计 ──
        public static int Evaluations, MembersLeft, AlliancesDissolved;

        // ── 运行时数据（按世界 seed 重置）──
        private static int _worldSeed = int.MinValue;
        private static int _year = int.MinValue;
        private static readonly Dictionary<long, int> _lastWarYear = new Dictionary<long, int>();
        private static readonly Dictionary<long, int> _ties = new Dictionary<long, int>();
        private static int _tiesYear = int.MinValue;
        private static readonly Dictionary<long, long> _lastKing = new Dictionary<long, long>();
        private static readonly Dictionary<long, int> _kingChangedYear = new Dictionary<long, int>();

        public static void Reset()
        {
            _worldSeed = int.MinValue;
            _year = int.MinValue;
            _lastWarYear.Clear();
            _ties.Clear();
            _tiesYear = int.MinValue;
            _lastKing.Clear();
            _kingChangedYear.Clear();
            Evaluations = MembersLeft = AlliancesDissolved = 0;
        }

        // ═══════════ 外部记录（由其他系统调用）═══════════

        private static long PairKey(Kingdom a, Kingdom b)
        {
            long ia = 0, ib = 0;
            try { ia = a.getID(); } catch { }
            try { ib = b.getID(); } catch { }
            if (ia > ib) { long t = ia; ia = ib; ib = t; }
            return (ia << 32) | (ib & 0xFFFFFFFFL);
        }

        /// <summary>宣战时调用（OpinionPatch.OnWarStart）：记下这对国家的最近交战年（近 50 年算旧怨）。</summary>
        public static void NoteWar(Kingdom a, Kingdom b)
        {
            try
            {
                if (a == null || b == null || a == b) return;
                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (year <= 0) return;
                _lastWarYear[PairKey(a, b)] = year;
            }
            catch { }
        }

        /// <summary>赠礼/援助成功时调用（MoneyDiplomacy）：记一次成员间经济纽带。</summary>
        public static void NoteTie(Kingdom a, Kingdom b)
        {
            try
            {
                if (a == null || b == null || a == b) return;
                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (_tiesYear != year) { _ties.Clear(); _tiesYear = year; }
                long key = PairKey(a, b);
                int n = 0;
                _ties.TryGetValue(key, out n);
                _ties[key] = n + 1;
            }
            catch { }
        }

        // ═══════════ 年度结算 ═══════════

        public static void Tick()
        {
            if (!Enabled) return;
            try
            {
                if (World.world == null || World.world.alliances == null) return;

                int seed = 0;
                try { seed = MapBox.current_world_seed_id; } catch { }
                if (seed != _worldSeed)
                {
                    _worldSeed = seed;
                    _year = int.MinValue;
                    _lastWarYear.Clear();
                    _ties.Clear();
                    _tiesYear = int.MinValue;
                    _lastKing.Clear();
                    _kingChangedYear.Clear();
                }

                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }
                if (year == _year) return;
                _year = year;
                if (year <= 0) return;

                // 换王检测（王权动荡因素）
                try { TrackKings(year); } catch { }

                List<Alliance> list = World.world.alliances.list;
                if (list == null) return;

                Alliance[] snapshot = list.ToArray();
                for (int ai = 0; ai < snapshot.Length; ai++)
                {
                    Alliance al = snapshot[ai];
                    if (al == null || !al.isAlive()) continue;
                    try { EvaluateOne(al, year); } catch (Exception e) { ExtLog.Debug("AllianceStability.Evaluate: " + e.Message); }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("AllianceStability.Tick: " + e.Message);
            }
        }

        private static void TrackKings(int pYear)
        {
            try
            {
                List<Kingdom> ks = World.world.kingdoms.list;
                if (ks == null) return;
                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom k = ks[i];
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }
                    long kid = 0;
                    try { kid = k.getID(); } catch { }
                    if (kid == 0) continue;
                    long kingId = 0;
                    try { if (k.king != null) kingId = k.king.getID(); } catch { }
                    long old;
                    if (_lastKing.TryGetValue(kid, out old) && old != 0 && kingId != 0 && old != kingId)
                    {
                        _kingChangedYear[kid] = pYear;
                    }
                    _lastKing[kid] = kingId;
                }
            }
            catch { }
        }

        private static void EvaluateOne(Alliance pAlliance, int pYear)
        {
            List<Kingdom> raw = pAlliance.kingdoms_list;
            if (raw == null) return;
            List<Kingdom> members = new List<Kingdom>();
            for (int i = 0; i < raw.Count; i++)
            {
                Kingdom k = raw[i];
                if (k == null || k.data == null) continue;
                try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }
                members.Add(k);
            }
            if (members.Count < 2) return;

            Evaluations++;

            // ── 读取/初始化稳定度 ──
            int stab = -1;
            try { pAlliance.data.get(KeyStab, out stab, -1); } catch { }
            bool forced = false;
            try { forced = pAlliance.isForcedType(); } catch { }
            if (stab < 0) stab = forced ? INIT_FORCED : INIT_NORMAL;

            int n = members.Count;
            int delta = 0;
            var sb = new StringBuilder(160);

            // ① 成员数（核心）
            int memberDelta = MEMBER_PENALTY_PER * (n - 2);
            if (memberDelta < MEMBER_PENALTY_CAP) memberDelta = MEMBER_PENALTY_CAP;
            delta += memberDelta;
            sb.Append("成员 ").Append(memberDelta.ToString("+0;-0;0"));

            // ② 共同敌人 / 厌战
            int warCount = 0;
            try
            {
                foreach (War w in pAlliance.getWars(false))
                {
                    if (w != null) warCount++;
                }
            }
            catch { }
            int warYears = 0;
            try { pAlliance.data.get(KeyWarYears, out warYears, 0); } catch { }
            warYears = warCount > 0 ? warYears + 1 : 0;
            try { pAlliance.data.set(KeyWarYears, warYears); } catch { }
            delta += warCount > 0 ? WAR_BONUS : PEACE_PENALTY;
            sb.Append(" 外敌 ").Append((warCount > 0 ? WAR_BONUS : PEACE_PENALTY).ToString("+0;-0;0"));
            if (warYears >= 5)
            {
                delta += WAR_WARY;
                sb.Append(" 厌战 ").Append(WAR_WARY.ToString("+0;-0;0"));
            }

            // ③ 霸权（首位度）
            int totalWar = 0, maxWar = 0;
            int[] warriors = new int[n];
            for (int i = 0; i < n; i++)
            {
                int wv = 0;
                try { wv = members[i].countTotalWarriors(); } catch { }
                if (wv < 0) wv = 0;
                warriors[i] = wv;
                totalWar += wv;
                if (wv > maxWar) maxWar = wv;
            }
            double share = totalWar > 0 ? (double)maxWar / totalWar : 0.5;
            if (share >= 0.55) { delta += HEGEMON_BONUS; sb.Append(" 霸权 ").Append(HEGEMON_BONUS.ToString("+0;-0;0")); }
            else if (share < 0.30) { delta += NO_LEADER_PENALTY; sb.Append(" 无首 ").Append(NO_LEADER_PENALTY.ToString("+0;-0;0")); }

            // ④ 成员间好感（原版 opinion 两两平均）+ ⑤ 历史恩怨
            double opSum = 0;
            int opPairs = 0;
            int grudge = 0;
            for (int i = 0; i < n; i++)
            {
                for (int j = i + 1; j < n; j++)
                {
                    Kingdom a = members[i];
                    Kingdom b = members[j];
                    try
                    {
                        var op = World.world.diplomacy.getOpinion(a, b);
                        if (op != null) { opSum += op.total; opPairs++; }
                    }
                    catch { }
                    int wy;
                    if (_lastWarYear.TryGetValue(PairKey(a, b), out wy) && wy > 0 && pYear - wy <= 50) grudge++;
                }
            }
            double avgOp = opPairs > 0 ? opSum / opPairs : 0;
            int opDelta = avgOp < 0 ? OPINION_LOW : avgOp < 20 ? OPINION_MID : avgOp >= 50 ? OPINION_HIGH : 0;
            delta += opDelta;
            sb.Append(" 好感 ").Append(opDelta.ToString("+0;-0;0")).Append("(").Append(avgOp.ToString("0")).Append(")");
            if (grudge > 0)
            {
                int gd = GRUDGE_PER * Math.Min(grudge, 4);
                if (gd < GRUDGE_CAP) gd = GRUDGE_CAP;
                delta += gd;
                sb.Append(" 恩怨 ").Append(gd.ToString("+0;-0;0")).Append("(").Append(grudge).Append("对)");
            }

            // ⑥ 文化 / 宗教 / 种族 异质
            int het = 0;
            try
            {
                long c0 = -1, r0 = -1;
                string s0 = null;
                bool cSet = false, rSet = false, sSet = false;
                bool cHet = false, rHet = false, sHet = false;
                for (int i = 0; i < n; i++)
                {
                    Kingdom m = members[i];
                    long cid = 0, rid = 0;
                    try { if (m.culture != null) cid = m.culture.getID(); } catch { }
                    try { if (m.religion != null) rid = m.religion.getID(); } catch { }
                    string sp = null;
                    try { sp = m.getSpecies(); } catch { }
                    if (!cSet) { c0 = cid; cSet = true; } else if (cid != c0) cHet = true;
                    if (!rSet) { r0 = rid; rSet = true; } else if (rid != r0) rHet = true;
                    if (!sSet) { s0 = sp; sSet = true; } else if (!string.Equals(sp, s0)) sHet = true;
                }
                if (cHet) het++;
                if (rHet) het++;
                if (sHet) het++;
            }
            catch { }
            int cultDelta = het == 0 ? CULTURE_UNIFORM : Math.Max(CULTURE_HET_CAP, CULTURE_HET_PER * het);
            delta += cultDelta;
            sb.Append(" 文化 ").Append(cultDelta.ToString("+0;-0;0")).Append("(").Append(het).Append("异)");

            // ⑦ 政体混杂
            int comm = 0, agr = 0, nom = 0;
            for (int i = 0; i < n; i++)
            {
                StateKind kk = StateKind.Agrarian;
                try { kk = StateKindSystem.GetKind(members[i]); } catch { }
                if (kk == StateKind.Commercial) comm++;
                else if (kk == StateKind.Nomadic) nom++;
                else agr++;
            }
            int regDelta = 0;
            if (comm == n) regDelta = REGIME_ALL_COMMERCIAL;
            else if (comm > 0 && (agr > 0 || nom > 0)) regDelta = REGIME_MIXED;
            else if (agr > 0 && nom > 0) regDelta = REGIME_MIXED;
            delta += regDelta;
            sb.Append(" 政体 ").Append(regDelta.ToString("+0;-0;0")).Append("(商").Append(comm).Append("/农").Append(agr).Append("/游").Append(nom).Append(")");

            // ⑧ 经济纽带（当年 成员间 赠礼/援助 次数）
            int ties = 0;
            if (_tiesYear == pYear)
            {
                for (int i = 0; i < n; i++)
                {
                    for (int j = i + 1; j < n; j++)
                    {
                        int tv;
                        if (_ties.TryGetValue(PairKey(members[i], members[j]), out tv)) ties += tv;
                    }
                }
            }
            int tieDelta = ties >= 4 ? TIE_BONUS : ties == 0 ? NO_TIE_PENALTY : 0;
            delta += tieDelta;
            sb.Append(" 纽带 ").Append(tieDelta.ToString("+0;-0;0")).Append("(").Append(ties).Append("次)");

            // ⑨ 殖民强绑
            int colDelta = 0;
            int newCol = 0, unrestCol = 0;
            for (int i = 0; i < n; i++)
            {
                Kingdom m = members[i];
                StateKind kk = StateKind.Agrarian;
                try { kk = StateKindSystem.GetKind(m); } catch { }
                if (kk != StateKind.Colony) continue;
                int since = 0;
                try { m.data.get(ColonySystem.KeySince, out since, 0); } catch { }
                if (since > 0 && pYear - since <= 3) newCol++;
                int unrest = 0;
                try { m.data.get(ColonySystem.KeyTermUnrest, out unrest, 0); } catch { }
                if (unrest >= 8) unrestCol++;
            }
            if (unrestCol > 0) colDelta += COLONY_UNREST;
            if (newCol > 0) colDelta += COLONY_NEW;
            delta += colDelta;
            if (colDelta != 0) sb.Append(" 殖民 ").Append(colDelta.ToString("+0;-0;0"));

            // ⑩ 王权动荡
            int unstable = 0;
            for (int i = 0; i < n; i++)
            {
                long kid = 0;
                try { kid = members[i].getID(); } catch { }
                int chy;
                if (_kingChangedYear.TryGetValue(kid, out chy) && chy > 0 && pYear - chy <= 2) unstable++;
            }
            if (unstable > 0)
            {
                int kd = Math.Max(UNREST_KING_CAP, UNREST_KING * unstable);
                delta += kd;
                sb.Append(" 王权 ").Append(kd.ToString("+0;-0;0")).Append("(").Append(unstable).Append("国)");
            }

            // ⑪ 联盟年龄
            int founded = -1;
            try { if (pAlliance.data.created_time >= 0) founded = Date.getYear(pAlliance.data.created_time); } catch { }
            int age = founded > 0 ? pYear - founded : 0;
            int ageDelta = age > 0 && age <= 3 ? AGE_YOUNG : age > 20 ? AGE_OLD : 0;
            if (ageDelta != 0) { delta += ageDelta; sb.Append(" 年龄 ").Append(ageDelta.ToString("+0;-0;0")); }

            // ⑫ 经济萧条（成员城平均繁荣）
            double prosSum = 0;
            int prosN = 0;
            for (int i = 0; i < n; i++)
            {
                try
                {
                    List<City> cs = members[i].cities;
                    if (cs == null) continue;
                    for (int ci = 0; ci < cs.Count; ci++)
                    {
                        City c = cs[ci];
                        if (c == null || c.data == null) continue;
                        int pr = -1;
                        try { c.data.get(EconomySystem.KeyProsperity, out pr, -1); } catch { }
                        if (pr >= 0) { prosSum += pr; prosN++; }
                    }
                }
                catch { }
            }
            if (prosN > 0)
            {
                double avgPros = prosSum / prosN;
                int pd = avgPros < 30 ? PROSPERITY_LOW : avgPros >= 50 ? PROSPERITY_HIGH : 0;
                if (pd != 0) { delta += pd; sb.Append(" 繁荣 ").Append(pd.ToString("+0;-0;0")).Append("(").Append(avgPros.ToString("0")).Append(")"); }
            }

            // ⑬ 强制型自然衰减
            if (forced) { delta += FORCED_DECAY; sb.Append(" 强制 ").Append(FORCED_DECAY.ToString("+0;-0;0")); }

            // 平滑封顶
            if (delta > MAX_DELTA) delta = MAX_DELTA;
            if (delta < -MAX_DELTA) delta = -MAX_DELTA;

            int newStab = stab + delta;
            if (newStab < 0) newStab = 0;
            if (newStab > 100) newStab = 100;

            try { pAlliance.data.set(KeyStab, newStab); } catch { }

            ExtLog.Info($"AllyStab: [{pAlliance.name}] 稳定 {stab} → {newStab}（{n} 国；{sb}；Δ {delta:+0;-0;0}）");

            // ── 阈值后果 ──
            if (newStab >= 50) return;

            try
            {
                if (newStab < 10)
                {
                    // 瓦解：直接解散联盟
                    AlliancesDissolved++;
                    ExtLog.Info($"AllyStab: [{pAlliance.name}] 稳定 {newStab} < 10 → 联盟瓦解（{n} 国各自为政）");
                    try { if (members.Count > 0) ZongFaZhiExt.Chronicle.Ext1Chronicle.AllianceCollapsed(members[0], pAlliance.name, members); } catch { }
                    try { World.world.alliances.dissolveAlliance(pAlliance); } catch { }
                    return;
                }

                double roll;
                try { roll = Randy.randomFloat(0f, 1f); } catch { roll = UnityEngine.Random.value; }

                int leaveCount = 0;
                if (newStab >= 30)
                {
                    double pLeave = (50 - newStab) / 50.0 * 0.30;
                    if (roll < pLeave) leaveCount = 1;
                }
                else
                {
                    double pLeave = 0.25 + (30 - newStab) / 30.0 * 0.25;
                    if (roll < pLeave) leaveCount = 1;
                    if (leaveCount > 0 && newStab < 20)
                    {
                        double roll2;
                        try { roll2 = Randy.randomFloat(0f, 1f); } catch { roll2 = UnityEngine.Random.value; }
                        if (roll2 < 0.5 && n > 2) leaveCount = 2;
                    }
                }
                if (leaveCount <= 0) return;

                List<Kingdom> alive = new List<Kingdom>(members);
                int leftNow = 0;
                for (int li = 0; li < leaveCount && alive.Count > 2; li++)
                {
                    // 选「最不满」的成员
                    Kingdom worst = PickMostDissatisfied(alive, pYear);
                    if (worst == null) break;

                    if (LeaveAlliance(pAlliance, worst))
                    {
                        leftNow++;
                        MembersLeft++;
                        alive.Remove(worst);
                    }
                }
                if (leftNow <= 0) return;

                int curStab = newStab + LEFT_STAB_BONUS * leftNow;
                if (curStab > 100) curStab = 100;
                try { pAlliance.data.set(KeyStab, curStab); } catch { }
                ExtLog.Info($"AllyStab: [{pAlliance.name}] 稳定 {newStab}（动摇）→ 退盟 {leftNow} 国，剩 {alive.Count} 国；稳定 +{LEFT_STAB_BONUS * leftNow} → {curStab}");

                if (alive.Count <= 1)
                {
                    AlliancesDissolved++;
                    ExtLog.Info($"AllyStab: [{pAlliance.name}] 退盟后只剩 {alive.Count} 国 → 联盟解散");
                    try { if (members.Count > 0) ZongFaZhiExt.Chronicle.Ext1Chronicle.AllianceCollapsed(members[0], pAlliance.name, members); } catch { }
                    try { World.world.alliances.dissolveAlliance(pAlliance); } catch { }
                }
            }
            catch (Exception e) { ExtLog.Debug("AllianceStability.后果: " + e.Message); }
        }

        /// <summary>挑选最想退盟的成员：与盟内平均好感最低、异质、弱、殖民地、换王、旧怨者优先。</summary>
        private static Kingdom PickMostDissatisfied(List<Kingdom> pMembers, int pYear)
        {
            try
            {
                int n = pMembers.Count;
                if (n < 2) return null;

                int totalWar = 0;
                for (int i = 0; i < n; i++)
                {
                    int wv = 0;
                    try { wv = pMembers[i].countTotalWarriors(); } catch { }
                    totalWar += Math.Max(0, wv);
                }

                Kingdom best = null;
                double bestScore = double.MinValue;
                for (int i = 0; i < n; i++)
                {
                    Kingdom m = pMembers[i];
                    double score = 0;

                    // 平均好感（越低越不满）
                    double opSum = 0;
                    int opN = 0;
                    for (int j = 0; j < n; j++)
                    {
                        if (i == j) continue;
                        try
                        {
                            var op = World.world.diplomacy.getOpinion(m, pMembers[j]);
                            if (op != null) { opSum += op.total; opN++; }
                        }
                        catch { }
                    }
                    double avgOp = opN > 0 ? opSum / opN : 0;
                    score += -avgOp;

                    // 实力占比低 → 更没话语权
                    int wv = 0;
                    try { wv = m.countTotalWarriors(); } catch { }
                    double share = totalWar > 0 ? (double)Math.Max(0, wv) / totalWar : 0.5;
                    if (share < 0.35 / n) score += 8;   // 明显弱于平均
                    else if (share < 0.7 / n) score += 4;

                    // 殖民地（强绑）→ 更想走
                    StateKind kk = StateKind.Agrarian;
                    try { kk = StateKindSystem.GetKind(m); } catch { }
                    if (kk == StateKind.Colony) score += 10;

                    // 换王近 2 年 → 内政不稳
                    long kid = 0;
                    try { kid = m.getID(); } catch { }
                    int chy;
                    if (_kingChangedYear.TryGetValue(kid, out chy) && chy > 0 && pYear - chy <= 2) score += 6;

                    // 与成员旧怨
                    for (int j = 0; j < n; j++)
                    {
                        if (i == j) continue;
                        int wy;
                        if (_lastWarYear.TryGetValue(PairKey(m, pMembers[j]), out wy) && wy > 0 && pYear - wy <= 50) score += 3;
                    }

                    if (score > bestScore) { bestScore = score; best = m; }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>让某国退出联盟（战争中走安全退出，避免 War.leaveWar 误伤）；退盟好感 −15。</summary>
        private static bool LeaveAlliance(Alliance pAlliance, Kingdom pMember)
        {
            try
            {
                if (pAlliance == null || pMember == null) return false;

                int warCount = 0;
                try { foreach (War w in pAlliance.getWars(false)) { if (w != null) warCount++; } } catch { }

                if (warCount == 0)
                {
                    pAlliance.leave(pMember, false);
                }
                else
                {
                    // 同本体 AllianceReviewService 的安全退出：不走 War.leaveWar
                    try { pAlliance.kingdoms_hashset.Remove(pMember); } catch { }
                    try { pMember.allianceLeave(pAlliance); } catch { }
                    try { pAlliance.kingdoms_list.Remove(pMember); } catch { }
                }

                // 与其余成员好感 −15（记「退盟」）
                List<Kingdom> rest = pAlliance.kingdoms_list;
                if (rest != null)
                {
                    for (int i = 0; i < rest.Count; i++)
                    {
                        Kingdom o = rest[i];
                        if (o == null || o == pMember) continue;
                        try { OpinionSystem.AddDelta(pMember, o, LEFT_OPINION, "退盟"); } catch { }
                    }
                }
                return true;
            }
            catch (Exception e)
            {
                ExtLog.Debug("AllianceStability.LeaveAlliance: " + e.Message);
                return false;
            }
        }
    }
}
