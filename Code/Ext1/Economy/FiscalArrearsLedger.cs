using System;
using System.Collections.Generic;

namespace ZongFaZhiExt.Economy
{
    /// <summary>逐国财政旧账：只由已发生的年度真实欠付积累，不用H倒推；非会计债权凭证，是政治上的未清欠付存量。</summary>
    internal sealed class FiscalArrearsState
    {
        public int lastYear = -1;
        public bool dormant;
        public long unpaidDebt, totalUnpaid, totalRepaid;
        public int unpaidStreak, onTimeStreak;
        public int lastUnpaid, lastObligation;
        // 2026-12-29 财政入史：只追踪当前这一笔旧账 episode 的真实里程碑与实补君主。
        public int episodeStartYear = -1;
        public long episodeAccrued, episodeRepaid, episodeDeserters;
        public int episodePayments;
        public bool extinctionRecorded;
        public List<ZongFaZhiExt.Chronicle.FiscalRulerCredit> episodeCredits =
            new List<ZongFaZhiExt.Chronicle.FiscalRulerCredit>();
    }

    /// <summary>
    /// 2026-12-29 财政硬后果：真实欠付累积为旧账，年度有余先补旧账（从国库实转居民，不新发信用）。
    /// 旧账及连续欠付直接扣城市忠诚、放宽军头夺城门槛、提高都尉胜算，并增强高E权臣的篡位图谋/成功率。
    /// 低置信/零年度应付样本不积累、不惩罚；正常国家足额支付后逐步清偿，避免永久死亡螺旋。
    /// </summary>
    public static class FiscalArrearsLedger
    {
        private static readonly Dictionary<long, FiscalArrearsState> States = new Dictionary<long, FiscalArrearsState>();

        public static long TotalUnpaidAccumulated, TotalRepaid;
        public static int ActiveDebtors, MaxDebtRatioPermille, MaxUnpaidStreak;
        public static int ArmyDesertersThisYear, OfficerCoupTriggersWithArrears;

        public static void Reset()
        {
            States.Clear();
            TotalUnpaidAccumulated = TotalRepaid = 0;
            ActiveDebtors = MaxDebtRatioPermille = MaxUnpaidStreak = 0;
            ArmyDesertersThisYear = OfficerCoupTriggersWithArrears = 0;
        }

        public static void ResetYearDiagnostics() { ArmyDesertersThisYear = 0; OfficerCoupTriggersWithArrears = 0; }

        private static FiscalArrearsState Get(Kingdom k)
        {
            if (k == null || k.data == null) return null;
            long id;
            try { id = k.getID(); } catch { return null; }
            FiscalArrearsState s;
            States.TryGetValue(id, out s);
            return s;
        }

        public static long GetDebt(Kingdom k)
        {
            FiscalArrearsState s = Get(k);
            return s == null || s.dormant ? 0 : s.unpaidDebt;
        }

        public static int GetUnpaidStreak(Kingdom k)
        {
            FiscalArrearsState s = Get(k);
            return s == null || s.dormant ? 0 : s.unpaidStreak;
        }

        public static int DebtRatioPermille(Kingdom k)
        {
            FiscalArrearsState s = Get(k);
            if (s == null || s.dormant || s.unpaidDebt <= 0) return 0;
            long denom = Math.Max(1, s.lastObligation);
            long r = s.unpaidDebt * 1000L / denom;
            return r <= 0 ? 0 : (r >= 1000L ? 1000 : (int)r);
        }

        /// <summary>在CaptureDynastyFiscalSamples写入本年样本后调用；此处s就是即将存入的样本副本。</summary>
        internal static void ObserveYear(int pYear, Kingdom pKingdom, ref DynastyFiscalSample pSample, List<City> pCities)
        {
            if (pKingdom == null || pKingdom.data == null) return;
            long id;
            try { id = pKingdom.getID(); } catch { return; }
            FiscalArrearsState s;
            if (!States.TryGetValue(id, out s) || s == null)
            {
                s = new FiscalArrearsState();
                States[id] = s;
            }
            if (s.lastYear == pYear) return;
            s.lastYear = pYear;
            s.dormant = pSample.lowConfidence;
            s.lastObligation = Math.Max(0, pSample.annualObligation);
            s.lastUnpaid = Math.Max(0, pSample.annualUnpaid);
            if (s.dormant || s.lastObligation <= 0) return;
            // A living, normal account is being observed again: if a prior removal was only an
            // old-object duplicate, it may legitimately earn a fresh obituary on its next end.
            s.extinctionRecorded = false;

            if (s.lastUnpaid > 0)
            {
                bool started = s.unpaidDebt <= 0 || s.episodeStartYear < 0;
                if (started)
                {
                    s.episodeStartYear = pYear;
                    s.episodeAccrued = s.episodeRepaid = s.episodeDeserters = 0;
                    s.episodePayments = 0;
                    s.episodeCredits.Clear();
                }
                s.unpaidDebt += s.lastUnpaid;
                s.totalUnpaid += s.lastUnpaid;
                TotalUnpaidAccumulated += s.lastUnpaid;
                s.episodeAccrued += s.lastUnpaid;
                s.unpaidStreak++;
                s.onTimeStreak = 0;
                if (started)
                    ZongFaZhiExt.Chronicle.FiscalChronicle.ArrearsBegan(
                        pKingdom, pYear, s.lastUnpaid, s.unpaidDebt, s.lastObligation);
            }
            else
            {
                s.unpaidStreak = 0;
                s.onTimeStreak++;
                // 当年足额且有超过一年基本应付的国库余量，才实际拿钱补旧账，优先还居民而不新发。
                if (s.unpaidDebt > 0)
                {
                    try
                    {
                        int treasury = EconomySystem.GetTreasury(pKingdom);
                        long room = (long)treasury - s.lastObligation;
                        if (room > 0)
                        {
                            int want = (int)Math.Min(s.unpaidDebt, Math.Min(room, int.MaxValue));
                            if (want > 0)
                            {
                                int got = EconomySystem.TakeTreasury(pKingdom, want);
                                if (got > 0)
                                {
                                    List<City> recipients = new List<City>();
                                    if (pCities != null)
                                    {
                                        for (int i = 0; i < pCities.Count; i++)
                                        {
                                            City c = pCities[i];
                                            if (c == null || c.data == null || c.kingdom != pKingdom) continue;
                                            int pop = 0;
                                            try { pop = c.getPopulationPeople(); } catch { pop = 0; }
                                            if (pop > 0) recipients.Add(c);
                                        }
                                    }
                                    int moved = recipients.Count > 0 ? FiscalCreditSystem.DistributeHouseholds(recipients, got) : 0;
                                    if (moved < got)
                                    {
                                        try { EconomySystem.AddTreasury(pKingdom, got - moved); } catch { }
                                    }
                                    if (moved > 0)
                                    {
                                        s.unpaidDebt -= moved;
                                        if (s.unpaidDebt < 0) s.unpaidDebt = 0;
                                        s.totalRepaid += moved;
                                        TotalRepaid += moved;
                                        bool firstRepayment = s.episodeRepaid <= 0;
                                        s.episodeRepaid += moved;
                                        s.episodePayments++;
                                        CreditReigningRuler(s, pKingdom, moved);
                                        pSample.cash = Math.Max(0, pSample.cash - moved);
                                        pSample.household += moved;
                                        long own = (long)pSample.cash + Math.Max(0, pSample.household);
                                        pSample.publicWealthSharePermille = own > 0
                                            ? (int)Math.Max(0, Math.Min(1000, (long)Math.Max(0, pSample.cash) * 1000L / own)) : 0;
                                        string kn = "?"; try { kn = pKingdom.name ?? "?"; } catch { }
                                        try { ZongFaZhiExt.ExtLog.Info($"FiscalArrears: {pYear} 年 [{kn}] 用国库余量实补旧账 {moved}（国库→居民，不新发） 旧账余 {s.unpaidDebt} 连续欠付{s.unpaidStreak}年"); } catch { }
                                        if (s.unpaidDebt == 0)
                                        {
                                            try
                                            {
                                                ZongFaZhiExt.Chronicle.FiscalChronicle.ArrearsCleared(
                                                    pKingdom, pYear, s.episodeStartYear, s.episodeAccrued,
                                                    s.episodeRepaid, s.episodePayments, s.episodeDeserters,
                                                    s.episodeCredits);
                                            }
                                            catch (Exception e)
                                            {
                                                try { ZongFaZhiExt.ExtLog.Debug("FiscalArrearsLedger.HistoryClear: " + e.Message); } catch { }
                                            }
                                            // The next default is a new debt episode with its own start, payers and totals.
                                            s.episodeStartYear = -1;
                                            s.episodeAccrued = s.episodeRepaid = s.episodeDeserters = 0;
                                            s.episodePayments = 0;
                                            s.episodeCredits.Clear();
                                        }
                                        else if (firstRepayment)
                                        {
                                            try
                                            {
                                                ZongFaZhiExt.Chronicle.FiscalChronicle.FirstRepayment(
                                                    pKingdom, pYear, moved, s.unpaidDebt);
                                            }
                                            catch (Exception e)
                                            {
                                                try { ZongFaZhiExt.ExtLog.Debug("FiscalArrearsLedger.HistoryRepay: " + e.Message); } catch { }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception e) { try { ZongFaZhiExt.ExtLog.Debug("FiscalArrearsLedger.Repay: " + e.Message); } catch { } }
                }
            }
        }

        internal static void AfterSamples(int pYear)
        {
            int active = 0, maxRatio = 0, maxStreak = 0;
            foreach (var pair in States)
            {
                FiscalArrearsState s = pair.Value;
                if (s == null || s.lastYear != pYear || s.dormant || s.unpaidDebt <= 0) continue;
                active++;
                long d = Math.Max(1, s.lastObligation);
                int ratio = (int)Math.Min(1000L, s.unpaidDebt * 1000L / d);
                if (ratio > maxRatio) maxRatio = ratio;
                if (s.unpaidStreak > maxStreak) maxStreak = s.unpaidStreak;
            }
            ActiveDebtors = active; MaxDebtRatioPermille = maxRatio; MaxUnpaidStreak = maxStreak;
        }

        private static void CreditReigningRuler(FiscalArrearsState pState, Kingdom pKingdom, long pAmount)
        {
            if (pState == null || pKingdom == null || pAmount <= 0) return;
            Actor a = null;
            try { a = pKingdom.king; } catch { a = null; }
            if (a == null || a.data == null) return;
            long aid = -1;
            string an = string.Empty;
            try { aid = a.getID(); an = a.name ?? string.Empty; } catch { return; }
            if (aid < 0 || string.IsNullOrEmpty(an)) return;
            for (int i = 0; i < pState.episodeCredits.Count; i++)
            {
                ZongFaZhiExt.Chronicle.FiscalRulerCredit c = pState.episodeCredits[i];
                if (c == null || c.actorId != aid) continue;
                c.actorName = an;
                c.amount += pAmount;
                return;
            }
            pState.episodeCredits.Add(new ZongFaZhiExt.Chronicle.FiscalRulerCredit
            {
                actorId = aid,
                actorName = an,
                amount = pAmount
            });
        }

        /// <summary>中央军当年因旧欠账实际解甲者；只写首例、累计里程碑，绝不因概率公式本身写史。</summary>
        public static void NoteOldArrearsDeserters(Kingdom pKingdom, int pYear, int pThisYear)
        {
            if (pThisYear <= 0) return;
            try
            {
                FiscalArrearsState s = Get(pKingdom);
                if (s == null || s.unpaidDebt <= 0) return;
                long before = s.episodeDeserters;
                s.episodeDeserters += pThisYear;
                if (before <= 0)
                {
                    ZongFaZhiExt.Chronicle.FiscalChronicle.ArrearsDeserted(pKingdom, pYear, pThisYear, s.episodeDeserters);
                }
                else
                {
                    // 一局常可能绵延数十年；只通报累计跨过重大整数关口，绝不年复一年重复。
                    long[] marks = { 10L, 25L, 50L, 100L, 250L, 500L, 1000L };
                    for (int i = 0; i < marks.Length; i++)
                    {
                        if (before < marks[i] && s.episodeDeserters >= marks[i])
                        {
                            ZongFaZhiExt.Chronicle.FiscalChronicle.ArrearsDeserted(
                                pKingdom, pYear, pThisYear, s.episodeDeserters);
                            break;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                try { ZongFaZhiExt.ExtLog.Debug("FiscalArrearsLedger.HistoryDesert: " + e.Message); } catch { }
            }
        }

        /// <summary>FiscalContinuity 在原国移除前调用：只给确实有未清余额的债户写一次遗债失载。</summary>
        public static void NoteKingdomRemoved(Kingdom pKingdom, string pFallbackName, int pYear,
            bool pHasAssets, int pRecipients)
        {
            try
            {
                FiscalArrearsState s = Get(pKingdom);
                if (s == null || s.unpaidDebt <= 0 || s.extinctionRecorded) return;
                s.extinctionRecorded = true;
                ZongFaZhiExt.Chronicle.FiscalChronicle.ArrearsExtinguished(
                    pKingdom, pFallbackName, pYear, s.unpaidDebt, s.episodeAccrued,
                    s.episodeRepaid, s.episodeDeserters, pHasAssets, pRecipients, s.episodeCredits);
            }
            catch (Exception e)
            {
                try { ZongFaZhiExt.ExtLog.Debug("FiscalArrearsLedger.HistoryExtinct: " + e.Message); } catch { }
            }
        }

        // ── 硬后果读取：都只看真实欠付存量/连续年，不看H；低置信、无债返回0 ──
        public static int CityLoyaltyPenalty(Kingdom k)
        {
            FiscalArrearsState s = Get(k);
            if (s == null || s.dormant || s.unpaidDebt <= 0) return 0;
            int ratio = DebtRatioPermille(k);
            int penalty = ratio * 50 / 1000 + Math.Min(35, s.unpaidStreak * 6);
            return Math.Max(0, Math.Min(70, penalty));
        }

        /// <summary>都尉年叛乱概率直接加百分点；只对已有欠付国家生效。</summary>
        public static int OfficerChanceBonusPercent(Kingdom k)
        {
            FiscalArrearsState s = Get(k);
            if (s == null || s.dormant || s.unpaidDebt <= 0) return 0;
            return Math.Min(25, s.unpaidStreak * 4 + DebtRatioPermille(k) / 40);
        }

        /// <summary>旧账直接放宽都尉起事所需的低归化门槛，最高12点。</summary>
        public static int OfficerGateRelief(Kingdom k)
        {
            FiscalArrearsState s = Get(k);
            if (s == null || s.dormant || s.unpaidDebt <= 0) return 0;
            return Math.Min(12, s.unpaidStreak * 2 + DebtRatioPermille(k) / 120);
        }

        /// <summary>旧账导致每年额外逃兵比例‰；当年新欠饷仍由中央军原规则即时处理。</summary>
        public static int ArmyAttritionPermille(Kingdom k)
        {
            FiscalArrearsState s = Get(k);
            if (s == null || s.dormant || s.unpaidDebt <= 0) return 0;
            return Math.Min(250, s.unpaidStreak * 50 + DebtRatioPermille(k) / 20);
        }

        public static bool EliteCoupCondition(Kingdom k, out int elite, out int debtSeverity)
        {
            elite = 0; debtSeverity = 0;
            FiscalArrearsState s = Get(k);
            if (s == null || s.dormant || s.unpaidDebt <= 0 || s.unpaidStreak < 2) return false;
            DynastyFiscalSample sample;
            if (!FiscalCreditSystem.TryGetLatestDynastySample(k, out sample)) return false;
            elite = Math.Max(0, Math.Min(1000, sample.elitePressurePermille));
            if (elite < 700) return false;
            debtSeverity = Math.Min(1000, DebtRatioPermille(k) * 2); // 欠到半年应付=满强度
            return debtSeverity > 0;
        }

        /// <summary>高E且连续欠付两年：增强既有篡位图谋权重，E1000+欠账≥半年最高4倍。</summary>
        public static double UsurpationIntentMultiplier(Kingdom k)
        {
            int elite, debtSeverity;
            if (!EliteCoupCondition(k, out elite, out debtSeverity)) return 1.0;
            double eSev = Math.Max(0.0, Math.Min(1.0, (elite - 700) / 300.0));
            double dSev = debtSeverity / 1000.0;
            return 1.0 + 3.0 * (0.1 + 0.9 * eSev) * dSev;
        }

        /// <summary>同样条件提高既有篡位成功率，最高+15个百分点；不改无财政压力者。</summary>
        public static double UsurpationSuccessBonus(Kingdom k)
        {
            int elite, debtSeverity;
            if (!EliteCoupCondition(k, out elite, out debtSeverity)) return 0.0;
            double eSev = Math.Max(0.0, Math.Min(1.0, (elite - 700) / 300.0));
            double dSev = debtSeverity / 1000.0;
            return Math.Min(15.0, (5.0 + 10.0 * eSev) * dSev);
        }

        public static string Summary(Kingdom k)
        {
            FiscalArrearsState s = Get(k);
            if (s == null) return "";
            return "欠账" + s.unpaidDebt + "(" + DebtRatioPermille(k) + "‰)/连欠" + s.unpaidStreak + "年";
        }
    }
}
