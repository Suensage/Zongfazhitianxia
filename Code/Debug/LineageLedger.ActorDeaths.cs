using System.Collections.Generic;
using Chinese_Name.utils;

namespace Chinese_Name.debug;

/// <summary>
/// 普通人物死亡时冻结的死因。君主的死因一直保存在 ReignRecord；列传里多数人是
/// 宗室、官吏、军士或贼首，没有 ReignRecord，过去只能写一个「卒」。
/// 这里只补「死因」这项事实，国属仍由 DeathAffiliationRecord 单独保存。
/// </summary>
internal sealed class ActorDeathRecord
{
    public long actorId = -1L;
    public string cause = string.Empty;
    public string foe = string.Empty;
    public string attackType = string.Empty;
}

internal static partial class LineageLedger
{
    private static readonly Dictionary<long, ActorDeathRecord> ActorDeaths =
        new Dictionary<long, ActorDeathRecord>();

    /// <summary>确认死亡后调用；同一个人只认第一次有据的现场，不覆盖、不按姓名补。</summary>
    internal static void RecordActorDeath(long pActorId, DeathFact pFact)
    {
        if (ReadOnly || !WorldReady || pActorId < 0L
            || (string.IsNullOrEmpty(pFact.cause) && string.IsNullOrEmpty(pFact.attackType))) return;
        if (ActorDeaths.ContainsKey(pActorId)) return;
        ActorDeaths[pActorId] = new ActorDeathRecord
        {
            actorId = pActorId,
            cause = pFact.cause ?? string.Empty,
            foe = pFact.foe ?? string.Empty,
            attackType = pFact.attackType ?? string.Empty
        };
        _historyRevision++;
        _chroniclePending = true;
    }

    internal static bool TryReadActorDeathCause(long pActorId, out string pAttackType, out string pLegacyCause, out string pFoe)
    {
        pAttackType = string.Empty;
        pLegacyCause = string.Empty;
        pFoe = string.Empty;
        ActorDeathRecord record;
        if (!ActorDeaths.TryGetValue(pActorId, out record) || record == null) return false;
        pAttackType = record.attackType ?? string.Empty;
        pLegacyCause = record.cause ?? string.Empty;
        pFoe = record.foe ?? string.Empty;
        return pAttackType.Length > 0 || pLegacyCause.Length > 0;
    }

    private static void ResetActorDeaths() => ActorDeaths.Clear();

    private static void LoadActorDeaths(List<ActorDeathRecord> pRows)
    {
        if (pRows == null) return;
        for (int i = 0; i < pRows.Count; i++)
        {
            ActorDeathRecord row = pRows[i];
            if (row == null || row.actorId < 0L
                || (string.IsNullOrEmpty(row.cause) && string.IsNullOrEmpty(row.attackType))) continue;
            if (!ActorDeaths.ContainsKey(row.actorId))
            {
                ActorDeaths[row.actorId] = new ActorDeathRecord
                {
                    actorId = row.actorId,
                    cause = row.cause,
                    foe = row.foe ?? string.Empty,
                    attackType = row.attackType ?? string.Empty
                };
            }
        }
    }

    private static List<ActorDeathRecord> SnapshotActorDeaths()
    {
        List<ActorDeathRecord> rows = new List<ActorDeathRecord>(ActorDeaths.Count);
        foreach (KeyValuePair<long, ActorDeathRecord> pair in ActorDeaths)
        {
            ActorDeathRecord item = pair.Value;
            if (item == null) continue;
            rows.Add(new ActorDeathRecord
            {
                actorId = item.actorId, cause = item.cause, foe = item.foe, attackType = item.attackType
            });
        }
        rows.Sort((a, b) => a.actorId.CompareTo(b.actorId));
        return rows;
    }
}
