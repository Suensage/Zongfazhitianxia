using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 需求18：国家关系 7 态。
    ///
    /// ═══ 7 种状态 ═══
    ///
    ///   盟友 / 亲密 / 友好 / 普通 / 紧张 / 敌对 / 交战
    ///
    ///   · 盟友、交战 = 原版已有的硬状态（Alliance / War），优先于分数
    ///   · 其余 5 态由「好感度分数 F」分档：
    ///         F ≥  70 → 亲密
    ///         F ≥  30 → 友好
    ///         F ≥ −29 → 普通
    ///         F ≥ −59 → 紧张
    ///         F <  −59 → 敌对
    ///
    /// ═══ 分数模型 ═══
    ///
    ///   F = clamp( base + Δ , −100, +100 )
    ///
    ///   base = 原版 KingdomOpinion 换算（双向 opinion.total 的平均 ÷ 3，封顶 ±70）
    ///   Δ    = 我们的事件修正（劫掠 −25 / 宣战 −20 / 停战 +10 / 结盟 +20 / 同盟破裂 −25）
    ///          每年 ×0.85 衰减（→ 关系自然回暖，不会一劫掠就永远敌对）
    ///
    ///   一对国家一个关系（对称）：Δ 双方共享，base 取双向均值。
    ///
    /// ═══ 存储 ═══
    ///
    ///   每个王国的自定义字符串里存它参与的每一对关系：
    ///     键：ext1_rel_&lt;对方王国 id&gt;
    ///     值："delta|year|state"
    ///   双方都写一份（冗余存储，读时任一存在即可）。
    ///   另写摘要 ext1_relation_summary 给本体 UI 显示（「盟友 1 · 亲密 2 · …」）。
    ///
    /// ═══ 不改原版 ═══
    ///
    ///   不改原版 AI 的宣战/结盟判定；本系统只读原版 opinion / 战争 / 同盟，外加自己的事件修正。
    /// ═══
    /// </summary>
    internal static class OpinionSystem
    {
        // ── 存档键 ──
        public const string KeyPrefix = "ext1_rel_";
        public const string KeySummary = "ext1_relation_summary";

        public static bool Enabled = true;

        // ── 7 态阈值（用户确认：70 / 30 / −30 / −60）──
        public const int CLOSE_MIN = 70;
        public const int FRIENDLY_MIN = 30;
        /// <summary>普通下限：−29。≥ −29 为普通。</summary>
        public const int NEUTRAL_MIN = -29;
        /// <summary>紧张下限：−59。≥ −59 为紧张，否则敌对。</summary>
        public const int TENSE_MIN = -59;

        // ── 分数模型参数 ──
        public const double OPINION_DIVISOR = 3.0;
        public const int BASE_CAP = 70;
        public const double DELTA_DECAY = 0.85;
        public const double DELTA_CAP = 100.0;

        // ── 事件修正值（用户确认版）──
        public const int DELTA_RAID_SUCCESS = -25;
        public const int DELTA_RAID_FAIL = -10;
        public const int DELTA_WAR = -20;
        public const int DELTA_PEACE = 5;    // 2026-12-16 调低：停战 +10→+5（原来太容易把关系拉回友好 → 各国一直修好）
        public const int DELTA_ALLY = 20;
        public const int DELTA_ALLY_BREAK = -25;

        private const float TICK_INTERVAL = 6f;   // 2026-12-16 性能：关系摘要刷新 3s→6s（显示延迟可接受）

        // ── 运行态 ──
        private static int _worldSeed = int.MinValue;
        private static int _baseYear = int.MinValue;
        private static float _nextTick;
        private static readonly Dictionary<string, double> _baseCache = new Dictionary<string, double>();

        // ── 统计 ──
        public static int StateChanges, Deltas;

        public static void Reset()
        {
            _worldSeed = int.MinValue;
            _baseYear = int.MinValue;
            _nextTick = 0f;
            _baseCache.Clear();
            StateChanges = Deltas = 0;
        }

        // ═══════════ 基础：年份 / 键 ═══════════

        private static int CurrentYear()
        {
            try { return Date.getCurrentYear(); } catch { return 0; }
        }

        private static string PairKey(long pA, long pB)
        {
            return pA < pB ? (pA + ":" + pB) : (pB + ":" + pA);
        }

        public static string KeyFor(long pSelfId, long pOtherId)
        {
            return KeyPrefix + pOtherId;
        }

        // ═══════════ 读取 ═══════════

        private static bool TryReadDelta(Kingdom pSelf, long pOtherId,
                                         out double pDelta, out int pYear, out int pState)
        {
            pDelta = 0.0; pYear = int.MinValue; pState = -1;

            try
            {
                if (pSelf == null || pSelf.data == null) return false;

                string raw = string.Empty;
                pSelf.data.get(KeyPrefix + pOtherId, out raw, string.Empty);
                if (string.IsNullOrEmpty(raw)) return false;

                string[] parts = raw.Split('|');
                if (parts.Length < 3) return false;

                if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out pDelta)) return false;
                if (!int.TryParse(parts[1], out pYear)) return false;
                if (!int.TryParse(parts[2], out pState)) return false;
                return true;
            }
            catch { return false; }
        }

        private static void Write(Kingdom pA, Kingdom pB, double pDelta, int pYear, int pState)
        {
            string s = pDelta.ToString("0.###", CultureInfo.InvariantCulture) + "|" + pYear + "|" + pState;

            try { if (pA != null && pA.data != null) pA.data.set(KeyPrefix + pB.getID(), s); } catch { }
            try { if (pB != null && pB.data != null) pB.data.set(KeyPrefix + pA.getID(), s); } catch { }
        }

        /// <summary>事件修正 Δ（已按年份衰减）。</summary>
        public static double GetDelta(Kingdom pA, Kingdom pB)
        {
            if (pA == null || pB == null) return 0.0;

            double d; int y; int s;
            bool ok = TryReadDelta(pA, pB.getID(), out d, out y, out s);
            if (!ok) ok = TryReadDelta(pB, pA.getID(), out d, out y, out s);
            if (!ok) return 0.0;

            int years = CurrentYear() - y;
            if (years > 0) d *= Math.Pow(DELTA_DECAY, years);
            return d;
        }

        /// <summary>原版 opinion 换算出的基线分数（±70）。</summary>
        public static double GetBase(Kingdom pA, Kingdom pB)
        {
            try
            {
                if (World.world == null || World.world.diplomacy == null) return 0.0;
                if (!Usable(pA) || !Usable(pB)) return 0.0;

                int year = CurrentYear();
                if (year != _baseYear)
                {
                    _baseCache.Clear();
                    _baseYear = year;
                }

                string key = PairKey(pA.getID(), pB.getID());
                double v;
                if (_baseCache.TryGetValue(key, out v)) return v;

                KingdomOpinion o1 = null, o2 = null;
                try { o1 = World.world.diplomacy.getOpinion(pA, pB); } catch { }
                try { o2 = World.world.diplomacy.getOpinion(pB, pA); } catch { }

                double t1 = o1 != null ? o1.total : 0;
                double t2 = o2 != null ? o2.total : 0;

                v = ((t1 + t2) / 2.0) / OPINION_DIVISOR;
                if (v > BASE_CAP) v = BASE_CAP;
                if (v < -BASE_CAP) v = -BASE_CAP;

                _baseCache[key] = v;
                return v;
            }
            catch { return 0.0; }
        }

        // ═══════════ 分数与分档 ═══════════

        /// <summary>好感度分数 F（−100 ~ +100）。</summary>
        public static int GetScore(Kingdom pA, Kingdom pB)
        {
            try
            {
                double v = GetBase(pA, pB) + GetDelta(pA, pB);
                int f = (int)Math.Round(v);
                if (f > 100) f = 100;
                if (f < -100) f = -100;
                return f;
            }
            catch { return 0; }
        }

        public static RelationState StateFromScore(int pScore)
        {
            if (pScore >= CLOSE_MIN) return RelationState.Close;
            if (pScore >= FRIENDLY_MIN) return RelationState.Friendly;
            if (pScore >= NEUTRAL_MIN) return RelationState.Neutral;
            if (pScore >= TENSE_MIN) return RelationState.Tense;
            return RelationState.Hostile;
        }

        public static bool IsAlly(Kingdom pA, Kingdom pB)
        {
            try
            {
                if (pA == null || pB == null || pA == pB) return false;
                if (!Usable(pA) || !Usable(pB)) return false;

                Alliance aa = pA.getAlliance();
                Alliance ab = pB.getAlliance();
                return aa != null && ab != null && ReferenceEquals(aa, ab);
            }
            catch { return false; }
        }

        /// <summary>7 态判定：交战 &gt; 盟友 &gt; 分数分档。</summary>
        public static RelationState GetState(Kingdom pA, Kingdom pB)
        {
            if (pA == null || pB == null || pA == pB) return RelationState.Neutral;
            if (!Usable(pA) || !Usable(pB)) return RelationState.Neutral;

            try
            {
                if (pA.isInWarWith(pB)) return RelationState.War;
                if (IsAlly(pA, pB)) return RelationState.Ally;
                return StateFromScore(GetScore(pA, pB));
            }
            catch { return RelationState.Neutral; }
        }

        // ═══════════ 事件修正 ═══════════

        /// <summary>
        /// 给一对国家叠加事件修正（劫掠 / 宣战 / 停战 / 结盟 …）。
        /// 对称：双方看到同一个关系。
        /// pChronicle=false 时不由本方法写史官简报（劫掠等自带文案的事件自己写）。
        /// </summary>
        /// <summary>2026-12-15：可参与关系计算的王国（存活且有效）。死国/占位王国一律不碰——否则原版
        /// DiplomacyRelation.recalculate 会对死国调 Kingdom.isEnemy 并 NRE（报错刷屏）。</summary>
        private static bool Usable(Kingdom k)
        {
            if (k == null || k.data == null) return false;
            try
            {
                if (!k.exists || !k.isAlive() || k.isRekt()) return false;
            }
            catch { return false; }
            return true;
        }

        public static void AddDelta(Kingdom pA, Kingdom pB, int pDelta, string pReason, bool pChronicle = true)
        {
            if (!Enabled || pA == null || pB == null || pA == pB) return;
            if (pA.data == null || pB.data == null) return;
            if (!Usable(pA) || !Usable(pB)) return;

            try
            {
                RelationState before = GetState(pA, pB);

                int year = CurrentYear();
                double d = GetDelta(pA, pB) + pDelta;
                if (d > DELTA_CAP) d = DELTA_CAP;
                if (d < -DELTA_CAP) d = -DELTA_CAP;

                // 先写 delta，再按新值算状态，再补写 state
                Write(pA, pB, d, year, -1);
                RelationState after = GetState(pA, pB);
                Write(pA, pB, d, year, (int)after);

                Deltas++;

                string sign = pDelta >= 0 ? "+" + pDelta : pDelta.ToString();
                ExtLog.Info($"Opinion: [{pA.name} ⇄ {pB.name}] {pReason} {sign} → 分数 {GetScore(pA, pB)}（{Label(after)}）");

                if (before != after)
                {
                    StateChanges++;
                    ExtLog.Info($"Opinion: [{pA.name} ⇄ {pB.name}] 关系 {Label(before)} → {Label(after)}");

                    if (pChronicle) MaybeChronicleTransition(pA, pB, before, after);
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Opinion.AddDelta: " + e.Message);
            }
        }

        // ═══════════ 史官简报：重大的关系变化 ═══════════

        private static bool _chronicleReady;
        private static MethodInfo _miRecordCountryEvent;

        /// <summary>史官简报（世界全史）走本体 LineageLedger.RecordCountryEvent，事件类型用 Feud 等。</summary>
        private static void EnsureChronicle()
        {
            if (_chronicleReady) return;
            _chronicleReady = true;

            try
            {
                Type t = ZfzBridge.FindType("Chinese_Name.debug.LineageLedger");
                if (t == null)
                {
                    ExtLog.Warn("Opinion: 未找到 LineageLedger（史官简报不记）");
                    return;
                }

                _miRecordCountryEvent = ZfzBridge.FindMethod(t, "RecordCountryEvent", 15);
                if (_miRecordCountryEvent == null)
                    ExtLog.Warn("Opinion: 未找到 LineageLedger.RecordCountryEvent（史官简报不记）");
                else
                    ExtLog.Info("Opinion: 已接史官简报（LineageLedger.RecordCountryEvent）");
            }
            catch (Exception e)
            {
                ExtLog.Warn("Opinion: 史官简报接线失败 " + e.Message);
            }
        }

        /// <summary>
        /// 往史官简报（世界全史）记一条国交事件。
        /// pKind：Feud / Reconcile / AllianceFormed / AllianceBroken
        /// pText：完整成句（如「X入寇劫掠Y城，两国构怨。」）
        /// </summary>
        private static void RecordChronicle(Kingdom pA, Kingdom pB, string pKind, string pText, City pCity = null)
        {
            if (pA == null || pB == null || pA == pB) return;
            if (string.IsNullOrEmpty(pText)) return;

            EnsureChronicle();
            if (_miRecordCountryEvent == null) return;

            try
            {
                int year = CurrentYear();
                long cityId = pCity != null ? pCity.getID() : -1L;
                string cityName = pCity != null ? (pCity.name ?? string.Empty) : string.Empty;

                _miRecordCountryEvent.Invoke(null, new object[]
                {
                    pA.getID(),                    // pKingdomId
                    pKind,                         // pKind
                    year,                          // pYear
                    pB.getID(),                    // pRelatedKingdomId
                    cityId,                        // pCityId
                    cityName,                      // pCityName
                    string.Empty,                  // pOldName
                    pA.name ?? string.Empty,       // pNewName（事件发生时国名）
                    pText,                         // pNote（正文）
                    pB.name ?? string.Empty,       // pRelatedKingdomName
                    -1,                            // pDynastyIndex
                    -1L,                           // pImperialClaimantId
                    -1L,                           // pImperialClaimantReignId
                    null,                          // pRemovalEvidence
                    -1L                            // pCoupAttemptId
                });
            }
            catch (Exception e)
            {
                ExtLog.Debug("Opinion.RecordChronicle: " + e.Message);
            }
        }

        /// <summary>
        /// 关系状态跨档时，按「是否算大事」写史官简报。
        ///   · 恶化到 紧张/敌对（从 普通/友好/亲密/盟友）→ 「X与Y交恶，两国构怨。」（盟友 → 盟约破裂）
        ///   · 从 紧张/敌对 回到 普通/友好/亲密 → 「X与Y修好。」
        ///   · 转为盟友 → 「X与Y结盟。」
        ///   · 盟友 → 普通/友好/亲密 → 「X与Y盟约破裂。」
        ///   · 紧张 → 敌对 → 「X与Y交恶愈深，两国构怨。」
        ///   · 交战状态由全史战争条目负责，这里不重复记。
        /// </summary>
        private static void MaybeChronicleTransition(Kingdom pA, Kingdom pB, RelationState pBefore, RelationState pAfter)
        {
            if (pBefore == pAfter) return;
            if (pBefore == RelationState.War || pAfter == RelationState.War) return;

            bool wasBad = pBefore == RelationState.Tense || pBefore == RelationState.Hostile;
            bool nowBad = pAfter == RelationState.Tense || pAfter == RelationState.Hostile;

            string na = pA.name ?? string.Empty;
            string nb = pB.name ?? string.Empty;

            try
            {
                // 结盟
                if (pAfter == RelationState.Ally)
                {
                    RecordChronicle(pA, pB, "AllianceFormed", $"{na}与{nb}结盟。");
                    return;
                }

                // 恶化到紧张/敌对
                if (nowBad && !wasBad)
                {
                    if (pBefore == RelationState.Ally)
                        RecordChronicle(pA, pB, "AllianceBroken", $"{na}与{nb}盟约破裂，两国构怨。");
                    else
                        RecordChronicle(pA, pB, "Feud", $"{na}与{nb}交恶，两国构怨。");
                    return;
                }

                // 从紧张/敌对回升
                if (!nowBad && wasBad)
                {
                    RecordChronicle(pA, pB, "Reconcile", $"{na}与{nb}修好。");
                    return;
                }

                // 盟友 → 普通/友好/亲密（未到紧张敌对）
                if (pBefore == RelationState.Ally)
                {
                    RecordChronicle(pA, pB, "AllianceBroken", $"{na}与{nb}盟约破裂。");
                    return;
                }

                // 紧张 → 敌对：交恶加深
                if (pBefore == RelationState.Tense && pAfter == RelationState.Hostile)
                {
                    RecordChronicle(pA, pB, "Feud", $"{na}与{nb}交恶愈深，两国构怨。");
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Opinion.MaybeChronicleTransition: " + e.Message);
            }
        }

        /// <summary>
        /// 劫掠成功（需求17 劫掠系统调用）：
        ///   ① 好感 −25（不重复记「交恶」文案，下面自带劫掠文案）
        ///   ② 史官简报记一条「X入寇劫掠Y城，两国构怨。」
        /// </summary>
        public static void NoteRaid(Kingdom pRaider, Kingdom pVictim, City pVictimCity, int pDelta = DELTA_RAID_SUCCESS, bool pSuccess = true)
        {
            if (pRaider == null || pVictim == null || pRaider == pVictim) return;

            string raiderName = pRaider.name ?? string.Empty;
            string victimName = pVictim.name ?? string.Empty;
            string cityName = pVictimCity != null ? (pVictimCity.name ?? string.Empty) : string.Empty;

            string text;
            if (pSuccess)
            {
                text = string.IsNullOrEmpty(cityName)
                    ? $"{raiderName}入寇{victimName}，两国构怨。"
                    : $"{raiderName}入寇劫掠{cityName}，两国构怨。";
            }
            else
            {
                text = string.IsNullOrEmpty(cityName)
                    ? $"{raiderName}入寇{victimName}，失利而还，两国构怨。"
                    : $"{raiderName}入寇{cityName}，失利而还，两国构怨。";
            }

            try
            {
                RecordChronicle(pRaider, pVictim, "Feud", text, pVictimCity);
            }
            catch { }

            AddDelta(pRaider, pVictim, pDelta, "劫掠", false);
        }

        // ═══════════ 周期刷新 ═══════════

        /// <summary>
        /// 每 3 秒：刷新所有国家对的状态、写衰减后的 Δ、更新摘要。
        /// </summary>
        public static void Tick()
        {
            if (!Enabled) return;

            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextTick) return;
                _nextTick = now + TICK_INTERVAL;

                if (World.world == null || World.world.kingdoms == null) return;

                int seed = 0;
                try { seed = MapBox.current_world_seed_id; } catch { }
                if (seed != _worldSeed)
                {
                    _worldSeed = seed;
                    _baseCache.Clear();
                    _baseYear = int.MinValue;
                }

                List<Kingdom> list = World.world.kingdoms.list;
                if (list == null) return;

                var live = new List<Kingdom>();
                for (int i = 0; i < list.Count; i++)
                {
                    Kingdom k = list[i];
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }
                    live.Add(k);
                }

                if (live.Count == 0) return;

                int year = CurrentYear();

                var counts = new Dictionary<long, int[]>();
                for (int i = 0; i < live.Count; i++) counts[live[i].getID()] = new int[7];

                for (int i = 0; i < live.Count; i++)
                {
                    Kingdom a = live[i];

                    for (int j = i + 1; j < live.Count; j++)
                    {
                        Kingdom b = live[j];

                        RelationState st = GetState(a, b);
                        counts[a.getID()][(int)st]++;
                        counts[b.getID()][(int)st]++;

                        double d = GetDelta(a, b);

                        int prevState = -1;
                        double dummy; int dummyYear;
                        bool has = TryReadDelta(a, b.getID(), out dummy, out dummyYear, out prevState);
                        if (!has) TryReadDelta(b, a.getID(), out dummy, out dummyYear, out prevState);

                        bool stateChanged = prevState >= 0 && prevState != (int)st;

                        if (stateChanged)
                        {
                            StateChanges++;
                            ExtLog.Info($"Opinion: [{a.name} ⇄ {b.name}] 关系 {Label((RelationState)prevState)} → {Label(st)}（分数 {GetScore(a, b)}）");
                            MaybeChronicleTransition(a, b, (RelationState)prevState, st);
                        }

                        // 只在「有事件修正 / 状态变化 / 非普通」时写，避免给所有国家对都写存档
                        if (stateChanged || Math.Abs(d) > 0.05 || st != RelationState.Neutral || prevState >= 0)
                            Write(a, b, d, year, (int)st);
                    }
                }

                // 每个国家的关系统计摘要 → 给本体 UI 读
                for (int i = 0; i < live.Count; i++)
                {
                    Kingdom k = live[i];
                    string summary = BuildSummary(counts[k.getID()], live.Count - 1);
                    try { k.data.set(KeySummary, summary); } catch { }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Opinion.Tick: " + e.Message);
            }
        }

        private static string BuildSummary(int[] pCounts, int pTotalOthers)
        {
            if (pTotalOthers <= 0) return "无";

            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < pCounts.Length; i++)
            {
                if (pCounts[i] <= 0) continue;
                if (sb.Length > 0) sb.Append(" · ");
                sb.Append(Label((RelationState)i)).Append(' ').Append(pCounts[i]);
            }
            return sb.Length == 0 ? "—" : sb.ToString();
        }

        // ═══════════ 标签 ═══════════

        public static string Label(RelationState pState)
        {
            switch (pState)
            {
                case RelationState.Ally: return "盟友";
                case RelationState.Close: return "亲密";
                case RelationState.Friendly: return "友好";
                case RelationState.Neutral: return "普通";
                case RelationState.Tense: return "紧张";
                case RelationState.Hostile: return "敌对";
                case RelationState.War: return "交战";
                default: return pState.ToString();
            }
        }

        public static string Stat()
        {
            return $"关系变化 {StateChanges} 次，事件修正 {Deltas} 次";
        }
    }

    /// <summary>国家关系 7 态（按展示顺序排列）。</summary>
    public enum RelationState
    {
        Ally = 0,
        Close = 1,
        Friendly = 2,
        Neutral = 3,
        Tense = 4,
        Hostile = 5,
        War = 6
    }
}
