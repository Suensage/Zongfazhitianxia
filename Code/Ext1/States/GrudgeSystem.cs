using System;
using System.Collections.Generic;
using UnityEngine;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 2026-12-24：战败「屈辱」与长期记恨（借外交大修 DO 的 shame 思路，改成方向性国耻账）。
    ///
    ///   · 与 OpinionSystem 的对称好感不同：国耻只记在败国名下，指向胜国；胜国不会自动恨败国。
    ///   · 和谈实际执行后记屈辱：实际赔款 20 / 实际割城 40 / 实际称臣 60（取最高一项，不累加）。
    ///   · 同一败国对同一胜国累加，封顶 100；每年自然消退 2；降到 0 即了结。
    ///   · 存档：败国 kingdom.data 的 ext1_grudge_&lt;胜国ID&gt; + ext1_grudge_year（上次结算年）。
    ///   · 行为出口：WarAmbitionSystem 的复仇分支（≥30、实力≥对方75%、非盟友/和约期内、仍受大区限制）。
    ///     国耻只记方向性国仇，不改 OpinionSystem.GetScore / 原版好感；胜者若实际击败旧宿敌，旧耻清零（雪耻）。
    ///
    /// 日志：`Grudge: [败国] 受辱于 [胜国] +40（割城）→ 国耻 40（怀恨）`
    ///       `GrudgeDiag: 年 N —— 记恨 a 对，总国耻 b，最高 [败→胜] c`
    ///       `Grudge: [旧败国] 雪耻于 [旧胜国]，国耻 g → 0`
    /// </summary>
    internal static class GrudgeSystem
    {
        public const bool Enabled = true;
        public const string KeyPrefix = "ext1_grudge_";
        public const string KeyYear = "ext1_grudge_year";

        /// <summary>和谈窗口的条款行可读：本战最终记下的屈辱值。</summary>
        public const string KeyTreatyHumiliation = "ext1_treaty_humiliation";
        /// <summary>本战记辱后的累计国耻（旧怨可能叠加，UI 不拿「新增值」冒充累计值）。</summary>
        public const string KeyTreatyGrudgeAfter = "ext1_treaty_grudge_after";

        public const int MaxGrudge = 100;
        public const int DecayPerYear = 2;
        public const int HumiliationReparations = 20;
        public const int HumiliationCession = 40;
        public const int HumiliationSubmission = 60;
        public const int RevengeThreshold = 30;
        public const float RevengePowerRatio = 0.75f;
        public const float RevengeChancePerPoint = 0.001f;
        public const float RevengeChanceMax = 0.10f;

        public static int Recorded, PointsAdded, Avenged, Expired;

        public static void Reset()
        {
            Recorded = PointsAdded = Avenged = Expired = 0;
        }

        private static string KeyFor(long pWinnerId)
        {
            return KeyPrefix + pWinnerId;
        }

        private static bool Usable(Kingdom k)
        {
            if (k == null || k.data == null) return false;
            try { return k.exists && k.isAlive() && !k.isRekt(); } catch { return false; }
        }

        private static int ReadRaw(Kingdom pHolder, long pTargetId)
        {
            if (pHolder == null || pHolder.data == null || pTargetId < 0L) return 0;
            int g = 0;
            try { pHolder.data.get(KeyFor(pTargetId), out g, 0); } catch { g = 0; }
            if (g < 0) g = 0;
            if (g > MaxGrudge) g = MaxGrudge;
            return g;
        }

        private static void WriteRaw(Kingdom pHolder, long pTargetId, int pValue)
        {
            if (pHolder == null || pHolder.data == null || pTargetId < 0L) return;
            if (pValue < 0) pValue = 0;
            if (pValue > MaxGrudge) pValue = MaxGrudge;
            try { pHolder.data.set(KeyFor(pTargetId), pValue); } catch { }
        }

        /// <summary>败国（pLoser）对胜国（pWinner）当前国耻。方向不可反读。</summary>
        public static int Get(Kingdom pLoser, Kingdom pWinner)
        {
            if (!Enabled || pLoser == null || pWinner == null || ReferenceEquals(pLoser, pWinner)) return 0;
            if (!Usable(pLoser) || !Usable(pWinner)) return 0;
            return ReadRaw(pLoser, pWinner.getID());
        }

        public static string Label(int pGrudge)
        {
            if (pGrudge >= HumiliationSubmission) return "国耻";
            if (pGrudge >= RevengeThreshold) return "怀恨";
            if (pGrudge > 0) return "余怨";
            return "无";
        }

        /// <summary>按实际执行结果算屈辱：取最高一档，不重复累加同一和约的多项条款。</summary>
        public static int HumiliationFor(bool pPaid, bool pCeded, bool pSubmitted)
        {
            if (pSubmitted) return HumiliationSubmission;
            if (pCeded) return HumiliationCession;
            if (pPaid) return HumiliationReparations;
            return 0;
        }

        /// <summary>把某败国所有对外的国耻按经过年数补扣；年度 Tick 与成约前都会调用。</summary>
        private static void CatchUp(Kingdom pHolder, int pYear)
        {
            if (pHolder == null || pHolder.data == null || pYear <= 0) return;
            int last = 0;
            try { pHolder.data.get(KeyYear, out last, 0); } catch { last = 0; }
            if (last <= 0 || pYear <= last) return;
            int steps = pYear - last;
            if (steps > 500) steps = 500; // 防异常年份；正常局最多跨几百年
            int loss = steps * DecayPerYear;

            List<Kingdom> ks = null;
            try { if (World.world != null && World.world.kingdoms != null) ks = World.world.kingdoms.list; } catch { }
            if (ks != null)
            {
                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom target = ks[i];
                    if (target == null || target.data == null || ReferenceEquals(target, pHolder)) continue;
                    int old = ReadRaw(pHolder, target.getID());
                    if (old <= 0) continue;
                    int now = old - loss;
                    if (now <= 0)
                    {
                        WriteRaw(pHolder, target.getID(), 0);
                        Expired++;
                        try { ExtLog.Info($"Grudge: [{pHolder.name}] 对 [{target.name}] 的国耻尽释（原 {old}）"); } catch { }
                    }
                    else if (now != old) WriteRaw(pHolder, target.getID(), now);
                }
            }
            try { pHolder.data.set(KeyYear, pYear); } catch { }
        }

        /// <summary>和谈结束：先看胜方是否雪耻，再按实际执行条款给败方记新的屈辱。</summary>
        public static void NoteSettlement(War w, Kingdom pWinner, Kingdom pLoser, bool pPaid,
                                          bool pCeded, bool pSubmitted, bool pDecisiveWin, int pYear)
        {
            if (!Enabled || w == null || pWinner == null || pLoser == null) return;
            try
            {
                // 雪耻：旧败国后来真的打赢旧胜国（非白和），旧的国耻才清。
                if (pDecisiveWin)
                {
                    int old = Get(pWinner, pLoser);
                    if (old > 0)
                    {
                        WriteRaw(pWinner, pLoser.getID(), 0);
                        Avenged++;
                        ExtLog.Info($"Grudge: [{pWinner.name}] 雪耻于 [{pLoser.name}]，国耻 {old} → 0");
                        try { ZongFaZhiExt.Chronicle.Ext1Chronicle.Log(pWinner, "war", $"{pWinner.name}雪耻于{pLoser.name}。"); } catch { }
                    }
                }

                int add = HumiliationFor(pPaid, pCeded, pSubmitted);
                try { w.data.set(KeyTreatyHumiliation, add); } catch { }
                if (add <= 0) return;

                CatchUp(pLoser, pYear);
                int before = ReadRaw(pLoser, pWinner.getID());
                int now = Math.Min(MaxGrudge, before + add);
                WriteRaw(pLoser, pWinner.getID(), now);
                try { pLoser.data.set(KeyYear, pYear); } catch { }
                try { w.data.set(KeyTreatyGrudgeAfter, now); } catch { }

                Recorded++;
                PointsAdded += Math.Max(0, now - before);
                string why = pSubmitted ? "称臣" : pCeded ? "割城" : "赔款";
                ExtLog.Info($"Grudge: [{pLoser.name}] 受辱于 [{pWinner.name}] +{add}（{why}）→ 国耻 {now}（{Label(now)}）");
            }
            catch (Exception e) { SafetyGuard.Fail("国耻", e); ExtLog.Debug("Grudge.NoteSettlement: " + e.Message); }
        }

        /// <summary>一年一次：扣旧耻并打诊断。由 MoneyDiplomacySystem.Tick 的年度节拍调用（在 PeaceTalks 之前）。</summary>
        public static void Tick(int pYear)
        {
            if (!Enabled || pYear <= 0) return;
            if (!SafetyGuard.On("国耻")) return;
            try
            {
                if (World.world == null || World.world.kingdoms == null) return;
                List<Kingdom> ks = World.world.kingdoms.list;
                if (ks == null || ks.Count == 0) return;

                for (int i = 0; i < ks.Count; i++)
                    if (Usable(ks[i])) CatchUp(ks[i], pYear);

                int pairs = 0, total = 0, max = 0;
                string highest = "";
                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom holder = ks[i];
                    if (!Usable(holder)) continue;
                    for (int j = 0; j < ks.Count; j++)
                    {
                        Kingdom target = ks[j];
                        if (!Usable(target) || ReferenceEquals(holder, target)) continue;
                        int g = ReadRaw(holder, target.getID());
                        if (g <= 0) continue;
                        pairs++;
                        total += g;
                        if (g > max)
                        {
                            max = g;
                            highest = "[" + holder.name + "→" + target.name + "]";
                        }
                    }
                }
                if (pairs > 0)
                    ExtLog.Info($"GrudgeDiag: {pYear} 年 —— 记恨 {pairs} 对，总国耻 {total}，最高 {highest} {max}");
            }
            catch (Exception e) { SafetyGuard.Fail("国耻", e); ExtLog.Debug("Grudge.Tick: " + e.Message); }
        }

        /// <summary>复仇倾向：低于30不主动复仇；30以上按每点0.1%每年、最高10%。</summary>
        public static float RevengeChance(int pGrudge)
        {
            if (pGrudge < RevengeThreshold) return 0f;
            float c = pGrudge * RevengeChancePerPoint;
            return c > RevengeChanceMax ? RevengeChanceMax : c;
        }
    }
}
