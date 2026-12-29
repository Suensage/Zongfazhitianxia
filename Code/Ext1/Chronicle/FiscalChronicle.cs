using System;
using System.Collections.Generic;
using Chinese_Name.debug;

namespace ZongFaZhiExt.Chronicle
{
    /// <summary>某位实际在位的君主在一个欠账 episodes 内从国库实补的累计额（只用于真实列传事迹）。</summary>
    internal sealed class FiscalRulerCredit
    {
        public long actorId;
        public string actorName;
        public long amount;
    }

    /// <summary>
    /// 2026-12-29 财政旧账入史。只记真实发生过的里程碑，不逐年刷屏：
    /// 积欠首次形成 → 旧账逃兵首例/累计里程碑 → 首次实补 → 宿负尽偿 → 残国绝嗣遗债失载。
    /// 本纪用 ReignEvent.FISCAL；全史/史官简报用专用 CountryEventKind；列传只记有实证的偿债君主。
    /// </summary>
    internal static class FiscalChronicle
    {
        private static string N(long pValue)
        {
            if (pValue <= 0) return "零";
            return Chinese_Name.debug.ChronicleEvents.CountText((int)Math.Min(pValue, (long)int.MaxValue));
        }

        private static string NameOf(Kingdom pKingdom, string pFallback = null)
        {
            try
            {
                if (pKingdom != null && !string.IsNullOrEmpty(pKingdom.name)) return pKingdom.name;
            }
            catch { }
            return string.IsNullOrEmpty(pFallback) ? "某国" : pFallback;
        }

        private static void Both(Kingdom pKingdom, int pYear, string pKind, string pNote)
        {
            try { Ext1Chronicle.Log(pKingdom, ReignEvent.FISCAL, pNote, pYear); } catch { }
            try { Ext1Chronicle.RecordCountry(pKingdom, pKind, pNote, null, null, null, null, pYear); } catch { }
        }

        internal static void ArrearsBegan(Kingdom pKingdom, int pYear, long pAnnualUnpaid, long pDebt, long pObligation)
        {
            string kn = NameOf(pKingdom);
            // 只写真正新增的年度欠付，不把历史存量年度滚动一次就重复记。
            string note = $"{kn}岁计不给，府库始有积欠{N(pDebt)}。";
            Both(pKingdom, pYear, CountryEventKind.FiscalArrearsBegan, note);
        }

        internal static void ArrearsDeserted(Kingdom pKingdom, int pYear, int pThisYear, long pCumulative)
        {
            if (pThisYear <= 0 || pCumulative <= 0) return;
            string kn = NameOf(pKingdom);
            string note = pCumulative <= pThisYear
                ? $"{kn}旧饷未偿，宿卫军士始有解甲者。"
                : $"{kn}宿卫军士以旧饷久欠，前后解甲者已及{N(pCumulative)}人。";
            Both(pKingdom, pYear, CountryEventKind.FiscalArrearsDeserted, note);
        }

        internal static void FirstRepayment(Kingdom pKingdom, int pYear, long pAmount, long pRemaining)
        {
            if (pAmount <= 0) return;
            string kn = NameOf(pKingdom);
            string note = $"{kn}始以库藏余财实补旧账{N(pAmount)}，不新发信用，旧欠尚余{N(pRemaining)}。";
            Both(pKingdom, pYear, CountryEventKind.FiscalArrearsRepaid, note);
        }

        internal static void ArrearsCleared(Kingdom pKingdom, int pYear, int pStartYear,
            long pAccrued, long pRepaid, int pPayments, long pDeserters, List<FiscalRulerCredit> pCredits)
        {
            if (pRepaid <= 0) return;
            string kn = NameOf(pKingdom);
            string span = pStartYear > 0 && pYear >= pStartYear
                ? $"始自{N(pStartYear)}年，历{N((long)pYear - pStartYear + 1)}年而清"
                : "宿负已清";
            string guards = pDeserters > 0
                ? $"其间宿卫军士以旧饷未偿解甲者前后共{N(pDeserters)}人。"
                : string.Empty;
            string note = $"{kn}出库藏余财以偿宿负，实补{N(pRepaid)}，前后{N((long)pPayments)}偿，所偿不新发信用；{span}。{guards}";
            Both(pKingdom, pYear, CountryEventKind.FiscalArrearsCleared, note);
            AwardRepayers(pKingdom, pCredits);
        }

        internal static void ArrearsExtinguished(Kingdom pKingdom, string pFallbackName, int pYear,
            long pOutstanding, long pAccrued, long pRepaid, long pDeserters,
            bool pHasAssets, int pRecipients, List<FiscalRulerCredit> pCredits)
        {
            if (pOutstanding <= 0) return;
            string kn = NameOf(pKingdom, pFallbackName);
            string before = pRepaid > 0 ? $"前已实补{N(pRepaid)}，" : string.Empty;
            string assets = pHasAssets
                ? (pRecipients > 0
                    ? "府库余财虽为现存诸国所分继，旧负无所承，"
                    : "府库余财无主，旧负亦无所承，")
                : "府库无余，旧负无所归，";
            string guards = pDeserters > 0 ? $"宿卫旧饷未偿而解甲者累计{N(pDeserters)}人。" : string.Empty;
            string note = $"{kn}国绝，{before}积欠{N(pOutstanding)}未偿；{assets}债遂随国除。{guards}";
            try
            {
                Ext1Chronicle.RecordCountry(pKingdom, CountryEventKind.FiscalArrearsExtinguished, note,
                    null, null, null, null, pYear);
            }
            catch { }
            // 即使最终未能清偿全部，已拿库藏真金白银偿过的君主仍有可核实的理财事迹。
            AwardRepayers(pKingdom, pCredits);
        }

        /// <summary>
        /// 普通城市叛逆已由本体写入 REVOLT 本纪条目；欠账在当时实际生效时，给已有条目追加
        /// “时国用久绌…”的原因句，不另立重复本纪。全史/简报另记一条财政视角的专条。
        /// </summary>
        internal static void DebtDrivenRebellion(Kingdom pKingdom, int pYear,
            List<string> pCityNames, long pDebt, int pLoyaltyPenalty)
        {
            if (pKingdom == null || pYear <= 0 || pDebt <= 0 || pLoyaltyPenalty <= 0 ||
                pCityNames == null || pCityNames.Count == 0) return;
            string kn = NameOf(pKingdom);
            string cities = string.Join("、", pCityNames.ToArray());
            string note = $"{kn}时积欠{N(pDebt)}未偿，宿卫久饥，守吏离心，{cities}叛，自立为国。";
            try
            {
                Ext1Chronicle.RecordCountry(pKingdom, CountryEventKind.FiscalArrearsRevolt,
                    note, null, null, null, null, pYear);
            }
            catch { }
            try
            {
                ReignRecord record;
                if (LineageLedger.TryGetReigningRecord(pKingdom, out record) && record != null &&
                    record.events != null)
                {
                    const string cause = "时国用久绌，旧饷未偿，守吏离心。";
                    bool changed = false;
                    for (int n = 0; n < pCityNames.Count; n++)
                    {
                        string cityName = pCityNames[n] ?? string.Empty;
                        if (cityName.Length == 0) continue;
                        for (int i = record.events.Count - 1; i >= 0; i--)
                        {
                            ReignEvent e = record.events[i];
                            if (e == null || e.year != pYear || e.kind != ReignEvent.REVOLT ||
                                string.IsNullOrEmpty(e.text) || !e.text.Contains(cityName)) continue;
                            if (!e.text.Contains("旧饷未偿"))
                            {
                                e.text = e.text.TrimEnd() + cause;
                                changed = true;
                            }
                            break;
                        }
                    }
                    if (changed)
                    {
                        LineageLedger.FlushChronicle();
                        return;
                    }
                }
            }
            catch { }
            // Defensive fallback: if a future original path did not register REVOLT, still write
            // the fiscal event; never leave the historical fact unrecorded.
            try { Ext1Chronicle.Log(pKingdom, ReignEvent.FISCAL, note, pYear); } catch { }
        }

        private static void AwardRepayers(Kingdom pKingdom, List<FiscalRulerCredit> pCredits)
        {
            if (pCredits == null) return;
            for (int i = 0; i < pCredits.Count; i++)
            {
                FiscalRulerCredit c = pCredits[i];
                if (c == null || c.actorId < 0 || c.amount <= 0 || string.IsNullOrEmpty(c.actorName)) continue;
                try
                {
                    Ext1Chronicle.RecordDeed(c.actorId, c.actorName, pKingdom, null, "fiscal",
                        $"主政期间以库藏余财实补旧账{N(c.amount)}，不新发信用");
                }
                catch { }
            }
        }
    }
}
