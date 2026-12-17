using System;
using System.Collections.Generic;

namespace Chinese_Name.debug;

/// <summary>
/// 2026-12-19：劫掠掳走有职位者 → 因掠失位/失职的账本事实。
///   · 国王被掠：结束王任（ReignEndKind.Captured）、本纪写「为X所掠，失王位。」；
///   · 太守/都尉被掠：去职（见 AbductionOfficeService）；
///   · 被掠事实（DisplacementRecord.lostTitle）写「王位 / X城太守之职 / X城都尉之职」，列传「遭际」照录。
/// </summary>
internal static partial class LineageLedger
{
    /// <summary>国王被掠失位：结束当前王任并写本纪条目。返回是否确实结束了一任。</summary>
    internal static bool EndReignByAbduction(Kingdom kingdom, Actor actor, Kingdom by, int year)
    {
        if (ReadOnly || !_world_ready || kingdom == null || kingdom.data == null ||
            actor == null || actor.data == null || year < 0) return false;
        if (kingdom.king != actor) return false;
        ReignRecord record;
        if (!TryGetRecordForActor(kingdom, actor.data.id, out record) || record == null) return false;
        if (record.reignEndYear >= 0 || record.endSnapshotFinalized) return false;
        EndReignRecord(kingdom, record, year, ReignEndKind.Captured, "Abduction");
        string byName = by != null && by.data != null ? (by.name ?? string.Empty) : string.Empty;
        string text = byName.Length > 0 ? "为" + byName + "所掠，失王位。" : "被掠，失王位。";
        if (record.events == null) record.events = new List<ReignEvent>();
        if (!record.events.Exists(e => e != null && e.year == year && e.text == text))
            record.events.Add(new ReignEvent(year, ReignEvent.LAW, text));
        _historyRevision++;
        RequestChronicleFlush();
        return true;
    }

    /// <summary>
    /// 2026-12-19：在王国「当前该年那一任」君主的本纪里补一条事件（同 text 同年只写一次）。
    /// 用途：劫掠得人——掠入国本纪写「唐部落太守X掠A之B，得…」，原国本纪补「…入寇B，官X被掠，失其职」，
    /// 使被掠者两边本纪同载一事（视角不同、内容一致）。
    /// </summary>
    internal static bool AddAnnalEventForKingdom(Kingdom kingdom, int year, string text)
    {
        if (ReadOnly || !_world_ready || kingdom == null || kingdom.data == null ||
            string.IsNullOrEmpty(text) || year < 0) return false;
        KingdomLedger ledger;
        if (!_kingdoms.TryGetValue(kingdom.getID(), out ledger) || ledger == null || ledger.records == null) return false;
        ReignRecord record = null;
        for (int i = ledger.records.Count - 1; i >= 0; i--)
        {
            ReignRecord r = ledger.records[i];
            if (r == null || r.year > year) continue;
            record = r;
            if (r.reignEndYear < 0 || r.reignEndYear >= year) break;
        }
        if (record == null) return false;
        if (record.events == null) record.events = new List<ReignEvent>();
        if (record.events.Exists(e => e != null && e.year == year && e.text == text)) return false;
        record.events.Add(new ReignEvent(year, ReignEvent.WAR, text));
        _historyRevision++;
        RequestChronicleFlush();
        return true;
    }

    /// <summary>给同人同年最近一条被掠事实补「因掠失职」说明（在 RecordDisplacement 之后调用）。</summary>
    public static void RecordDisplacementLoss(long pActorId, int pYear, string pLostTitle)
    {
        if (ReadOnly || !_world_ready || pActorId < 0L || string.IsNullOrEmpty(pLostTitle)) return;
        for (int i = _displacements.Count - 1; i >= 0; i--)
        {
            DisplacementRecord fact = _displacements[i];
            if (fact == null || fact.actorId != pActorId || fact.year != pYear) continue;
            if (string.IsNullOrEmpty(fact.lostTitle)) fact.lostTitle = pLostTitle;
            _historyRevision++;
            return;
        }
    }
}
