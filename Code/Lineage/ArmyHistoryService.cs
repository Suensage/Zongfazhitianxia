using System.Collections.Generic;
using Chinese_Name.debug;
using Chinese_Name.utils;
using ZongFaZhiExt.Chronicle;

namespace Chinese_Name.lineage;

/// <summary>原版军团生命周期到军志账本的窄适配；不参与军团选择、任免或战斗决定。</summary>
internal static class ArmyHistoryService
{
    internal static void ObserveCreated(Army army)
    {
        if (!Writable(army)) return;
        int year = Date.getCurrentYear();
        // 原版 newArmy 先为首任都尉调用 Actor.setArmy；该事件已经入军一次。
        LineageLedger.ObserveArmy(Identity(army, year, true));
    }

    /// <summary>2026-12-22：军队建旁路/改名后，把账本里的军名同步成新军号（建旁路时记录先按自动名建了档）。</summary>
    internal static void ObserveRenamed(Army army)
    {
        try
        {
            if (army == null || army.data == null) return;
            LineageLedger.RenameArmyHistory(army.getID(), army.data.name ?? string.Empty);
        }
        catch { }
    }

    internal static void ObserveActorArmyChanged(Actor actor, long previousArmyId, Army currentArmy)
    {
        if (!LineageLedger.WorldReady || LineageLedger.ReadOnly || actor == null || actor.data == null) return;
        long currentArmyId = currentArmy == null || currentArmy.data == null ? -1L : currentArmy.getID();
        if (previousArmyId == currentArmyId) return;
        int year = Date.getCurrentYear();
        if (previousArmyId >= 0)
            LineageLedger.ObserveArmyDeparture(previousArmyId, actor.data.id, year,
                actor.isAlive() ? ArmyDepartureKind.Rotation : ArmyDepartureKind.Death);
        if (currentArmyId >= 0)
            LineageLedger.ObserveArmyJoin(Identity(currentArmy, year, false), actor.data.id, year);
        try { NoteArmyDeed(actor, previousArmyId, currentArmyId); } catch { }   // 2026-12-22 列传：参军 / 调隶 / 解甲
    }

    private static string ArmyNameOf(long pId)
    {
        try
        {
            if (pId < 0 || World.world == null || World.world.armies == null) return string.Empty;
            Army a = World.world.armies.get(pId);
            return a != null && a.data != null ? (a.name ?? string.Empty) : string.Empty;
        }
        catch { return string.Empty; }
    }

    /// <summary>2026-12-22：军籍变动写列传事迹 —— 从军（入「军」）/ 调隶（自「旧」调隶「新」）/ 解甲（活着离开军队）。</summary>
    private static void NoteArmyDeed(Actor actor, long previousArmyId, long currentArmyId)
    {
        try
        {
            if (actor == null || actor.data == null || !actor.isAlive()) return;
            string an = actor.name ?? string.Empty;
            Kingdom kd = null; try { kd = actor.kingdom; } catch { }
            City city = null; try { city = actor.city; } catch { }
            if (currentArmyId >= 0 && previousArmyId < 0)
            {
                string nm = ArmyNameOf(currentArmyId);
                if (string.IsNullOrEmpty(nm)) return;
                // 招安入军：由 ExecuteAmnesty 的「受招安，编为「军号」」事迹代表，不重复写「从军」
                // 只对「本年是招安入军」的那批人省掉从军（他们已有受招安条）；招安军后来年检补员入军的仍写从军，否则只见年年解甲、不见从军。
                try { Army ca = World.world.armies.get(currentArmyId); if (ca != null && ZongFaZhiExt.Armies.AuxArmySystem.KindOf(ca) == "招安" && LineageLedger.HasDeedThisYear(actor.data.id, "amnesty")) return; } catch { }
                Ext1Chronicle.RecordDeed(actor.data.id, an, kd, city, "army", "从军，入「" + nm + "」");
            }
            else if (currentArmyId >= 0 && previousArmyId >= 0)
            {
                string nn = ArmyNameOf(currentArmyId);
                string on = ArmyNameOf(previousArmyId);
                if (string.IsNullOrEmpty(nn)) return;
                string txt = string.IsNullOrEmpty(on) ? "调隶「" + nn + "」" : "自「" + on + "」调隶「" + nn + "」";
                Ext1Chronicle.RecordDeed(actor.data.id, an, kd, city, "army", txt);
            }
            else if (currentArmyId < 0 && previousArmyId >= 0)
            {
                string on = ArmyNameOf(previousArmyId);
                string txt = string.IsNullOrEmpty(on) ? "解甲离军" : "解甲离军（原「" + on + "」）";
                Ext1Chronicle.RecordDeed(actor.data.id, an, kd, city, "army", txt);
            }
        }
        catch { }
    }

    /// <summary>由 KingDeathPatch 的确认死亡后置调用；只接收 die 前冻结的稳定 ID。</summary>
    internal static void ObserveDeath(long actorId, long armyId, int year)
    {
        if (!LineageLedger.WorldReady || LineageLedger.ReadOnly || actorId < 0 || armyId < 0 || year < 0) return;
        LineageLedger.ObserveArmyDeparture(armyId, actorId, year, ArmyDepartureKind.Death);
    }

    internal static void ObserveEnded(long armyId, int year, string kind)
    {
        if (!LineageLedger.WorldReady || LineageLedger.ReadOnly) return;
        LineageLedger.ObserveArmyEnd(armyId, year, kind);
    }

    internal static void ObserveAffiliation(Army army)
    {
        if (!Writable(army)) return;
        LineageLedger.ObserveArmy(Identity(army, Date.getCurrentYear(), false));
    }

    internal static void RefreshAfterLoad()
    {
        if (!LineageLedger.WorldReady || LineageLedger.ReadOnly || World.world == null || World.world.armies == null) return;
        int year = Date.getCurrentYear();
        // 世界就绪时军团 units 是延后重建的脏缓存；读档只走一次人物→军籍真值。
        var activeByArmy = new Dictionary<long, HashSet<long>>();
        foreach (Actor actor in World.world.units.getSimpleList())
        {
            Army army = actor?.army;
            if (army?.data == null || !IsActiveMember(actor, army)) continue;
            long armyId = army.getID();
            if (!activeByArmy.TryGetValue(armyId, out HashSet<long> active))
                activeByArmy.Add(armyId, active = new HashSet<long>());
            active.Add(actor.data.id);
        }
        var empty = new HashSet<long>();
        foreach (Army army in World.world.armies)
        {
            if (!Writable(army)) continue;
            activeByArmy.TryGetValue(army.getID(), out HashSet<long> active);
            LineageLedger.ObserveArmyBaseline(Identity(army, year, false), active ?? empty);
        }
    }

    internal static ArmyPersonnelView ReadPersonnel(Army army)
    {
        var view = new ArmyPersonnelView();
        if (army == null || army.data == null) return view;
        LineageLedger.TryReadArmyCoverage(army.getID(), out view.firstObservedYear, out view.personnelHistoryComplete);
        foreach (Actor actor in ActiveMembers(army))
        {
            VeteranProgress veteran = LineageLedger.ReadVeteran(actor.data.id);
            view.AddVeteran(veteran.Tier, veteran.FirstObservedYear >= 0);
        }
        return view;
    }

    internal static IEnumerable<Actor> ActiveMembers(Army army)
    {
        if (army?.data == null || !army.isAlive()) yield break;
        foreach (Actor actor in army.units)
            if (IsActiveMember(actor, army)) yield return actor;
    }

    internal static void ObserveEngagement(Army army, War war, Kingdom opponent)
    {
        if (!Writable(army)) return;
        int year = Date.getCurrentYear();
        LineageLedger.ObserveArmyEngagement(Identity(army, year, false), war.getID(),
            opponent.getID(), opponent.data.name, year);
    }

    internal static void ObserveNotableKill(Actor killer, Actor victim, War war, Kingdom opponent)
    {
        Army army = killer.army;
        if (!Writable(army)) return;
        int year = Date.getCurrentYear();
        ArmyIdentity identity = Identity(army, year, false);
        if (identity.KingdomId != killer.kingdom.getID()) return;
        LineageLedger.ObserveArmyNotableKill(identity, war.getID(), opponent.getID(), opponent.data.name,
            new ArmyNotableKill
            {
                victimId = victim.getID(), victimName = victim.getName(), killerName = killer.getName(),
                year = year, wasKing = victim.isKing()
            });
    }

    internal static ArmyHistoryView Read(Army army, bool includeSieges = true)
    {
        var source = new ArmyHistorySource { currentYear = Date.getCurrentYear() };
        if (army == null || army.data == null) return ArmyHistoryReport.Build(source);
        long armyId = army.getID();
        source.record = LineageLedger.ReadArmyHistory(armyId) ?? new ArmyRecord
        {
            armyId = armyId, armyName = army.data.name ?? string.Empty
        };
        source.generalships.AddRange(LineageLedger.CopyGeneralshipsForArmy(armyId));
        var seenWarIds = new HashSet<long>();
        foreach (ArmyEngagementRecord engagement in source.record.engagements)
        {
            if (!seenWarIds.Add(engagement.warId)) continue;
            AddWar(engagement.warId);
        }
        foreach (GeneralshipRecord term in source.generalships)
        {
            if (term.warIds == null) continue;
            foreach (long warId in term.warIds)
            {
                if (warId < 0 || !seenWarIds.Add(warId)) continue;
                AddWar(warId);
            }
        }
        if (includeSieges)
        {
            var termIds = new HashSet<long>();
            foreach (GeneralshipRecord term in source.generalships) termIds.Add(term.id);
            source.sieges.AddRange(LineageLedger.CopySiegeCredits(termIds));
            foreach (SiegeCreditRecord siege in source.sieges)
                foreach (long warId in siege.warIds)
                    if (seenWarIds.Add(warId)) AddWar(warId);
        }
        return ArmyHistoryReport.Build(source);

        void AddWar(long id)
        {
            WarRecord war = LineageLedger.CopyWarById(id);
            if (war == null) return;
            string currentName = World.world?.wars?.get(id)?.data?.name;
            if (!string.IsNullOrWhiteSpace(currentName)) war.name = currentName;
            source.wars.Add(war);
        }
    }

    private static bool IsActiveMember(Actor actor, Army army) =>
        actor != null && actor.data != null && actor.isAlive() && actor.army == army;

    private static ArmyIdentity Identity(Army army, int year, bool createdNow)
    {
        City city = army.getCity();
        // Army.getKingdom 优先读都尉国籍，城市易主时该值要在 setKingdom 返回后才更新。
        Kingdom kingdom = city != null ? city.kingdom : army.getKingdom();
        string armyName = army.data == null ? string.Empty : army.data.name ?? string.Empty;
        long cityId = city == null || city.data == null ? -1L : city.getID();
        string cityName = city == null || city.data == null ? string.Empty : city.data.name ?? string.Empty;
        long kingdomId = kingdom == null || kingdom.data == null ? -1L : kingdom.getID();
        string kingdomName = kingdom == null || kingdom.data == null ? string.Empty : kingdom.data.name ?? string.Empty;
        return createdNow
            ? ArmyIdentity.Known(army.getID(), armyName, cityId, cityName, kingdomId, kingdomName, year)
            : ArmyIdentity.Observed(army.getID(), armyName, cityId, cityName, kingdomId, kingdomName, year);
    }

    private static bool Writable(Army army)
    {
        return LineageLedger.WorldReady && !LineageLedger.ReadOnly && army != null && army.data != null;
    }
}
