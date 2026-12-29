using System;
using System.Collections.Generic;
using System.Text;
using Chinese_Name.utils;

namespace Chinese_Name.debug;

/// <summary>一次阅读所需的事实视图；不持久化，不收集或补写历史。纯构建入口显式传入当前年。</summary>
internal sealed class ChronicleVolumeSource
{
    internal long kingdomId;
    internal string name = string.Empty;
    internal KingdomLedger ledger;
    internal CountryRecord country;
    internal List<PolityView> polities = new List<PolityView>();
    internal List<ReignFact> reignFacts = new List<ReignFact>();
    internal List<ReignFact> imperialReigns = new List<ReignFact>();
    internal List<LordshipRecord> lordships = new List<LordshipRecord>();
    internal List<DisplacementRecord> displacements = new List<DisplacementRecord>();
    internal List<DeedRecord> deeds = new List<DeedRecord>();
    internal List<GeneralshipRecord> generalships = new List<GeneralshipRecord>();
    internal HashSet<long> activeGeneralshipIds = new HashSet<long>();
    internal List<ClanRecord> clans = new List<ClanRecord>();
    internal List<ClanChiefTerm> chiefs = new List<ClanChiefTerm>();
    // 仅包含适配入口已核对活人、城主对象与城市归国的现任证据。
    internal Dictionary<long, long> currentLords = new Dictionary<long, long>();
    // 谱系只读视图：父、世次、卒年与子嗣都从这里取，缺节点整段不出（宪法 10.11.6）。
    internal KinGraph graph;
    internal List<ChronicleVolumeSource> predecessors = new List<ChronicleVolumeSource>();
    // 前承切片以原朝窗口解释职官事实，不能用续统现任证明故朝开放任期。
    internal PolityView stage;
    internal long templeKingdomId = -1L;
    internal int templeDynastyIndex;
}

internal sealed class ChronicleBiography
{
    internal long actorId;
    internal string name = string.Empty;
    internal int kingTerms;
    internal int banditTerms;   // 2026-12-22：贼首（流寇王）任数（与「曾任国王」分开计）
    internal bool imperial;
    internal int governorYears;
    internal List<ChronicleVolumes.YearSpan> governorSpans = new List<ChronicleVolumes.YearSpan>();
    internal List<ReignRecord> reigns = new List<ReignRecord>();
    internal List<LordshipRecord> lordships = new List<LordshipRecord>();
    internal List<DisplacementRecord> displacements = new List<DisplacementRecord>();
    internal List<DeedRecord> deeds = new List<DeedRecord>();
    internal List<GeneralshipRecord> generalships = new List<GeneralshipRecord>();
    internal HashSet<long> activeGeneralshipIds = new HashSet<long>();
    internal List<ClanChiefTerm> chiefs = new List<ClanChiefTerm>();
    internal Dictionary<ReignRecord, ChronicleVolumeSource> reignSources = new Dictionary<ReignRecord, ChronicleVolumeSource>();
}

/// <summary>实录与列传的只读消费层。只认冻结身份与原文，不调用游戏对象、采集或账本写入口。</summary>
internal static class ChronicleVolumes
{
    internal static string BuildAnnals(long pKingdomId, DynastyScope pScope, int pOnlyDynasty = 0)
    {
        return BuildAnnals(ReadSource(pKingdomId, false), pScope, Date.getCurrentYear(), pOnlyDynasty);
    }

    internal static string BuildBiographies(long pKingdomId, int pCasualtyFactor = 1)
    {
        return BuildBiographies(ReadSource(pKingdomId, true), Date.getCurrentYear(), pCasualtyFactor);
    }

    internal static ChronicleVolumeSource ReadSource(long pKingdomId, bool pBiographies, bool pContinue = true)
    {
        ChronicleVolumeSource source = new ChronicleVolumeSource { kingdomId = pKingdomId };
        KingdomLedger ledger;
        if (LineageLedger.TryGet(pKingdomId, out ledger)) source.ledger = ledger;
        CountryRecord country;
        if (LineageLedger.TryGetCountry(pKingdomId, out country)) source.country = country;
        source.name = ledger != null ? ledger.name : country == null ? string.Empty : country.Name();
        source.polities = LineageLedger.PolitiesOf(pKingdomId);
        if (pContinue)
            foreach (PolityView stage in RestorationContinuity.Predecessors(pKingdomId, DynastyScope.All))
            {
                ChronicleVolumeSource previous = ReadSource(stage.kingdomId, false, false);
                previous.ledger = RestorationContinuity.Slice(stage);
                previous.polities = new List<PolityView> { stage };
                previous.stage = stage;
                previous.templeKingdomId = pKingdomId;
                previous.templeDynastyIndex = RestorationContinuity.ViewDynasty(pKingdomId, stage.kingdomId, stage.index);
                source.predecessors.Add(previous);
            }
        if (!pBiographies) return source;
        source.reignFacts = LineageLedger.CopyReignFacts();
        source.imperialReigns = LineageLedger.CopyImperialReigns();
        source.lordships = LineageLedger.CopyLordships();
        source.displacements = LineageLedger.CopyDisplacements();
        source.deeds = LineageLedger.CopyDeeds();
        source.generalships = LineageLedger.CopyGeneralships();
        if (World.world != null && World.world.armies != null)
            foreach (Army army in World.world.armies)
            {
                Actor captain = army == null ? null : army.getCaptain();
                if (captain == null || captain.data == null || !captain.isAlive()) continue;
                long activeId = LineageLedger.ActiveGeneralshipId(captain.data.id);
                if (activeId >= 0) source.activeGeneralshipIds.Add(activeId);
            }
        source.currentLords = LineageLedger.CurrentLordsOf(pKingdomId);
        source.clans = new List<ClanRecord>(LineageLedger.Clans());
        source.chiefs = new List<ClanChiefTerm>(ClanChiefArchive.All());
        source.graph = LineageLedger.Graph;
        foreach (ChronicleVolumeSource previous in source.predecessors) ShareBiographyFacts(source, previous);
        return source;
    }

    /// <summary>流寇实录（2026-12-20）：《国号》实录 + ext1_bandit_annals（第三人称、不写贬称）。非流寇返回 null。</summary>
    /// <summary>2026-12-20：是否流寇（现存流寇国 或 灭后实录缓存里有它）→ 无列传/无朝表。</summary>
    /// <summary>2026-12-22：贼号（流寇国名）判据 —— 末字为 贼/寇/盗/匪。</summary>
    private static bool IsBanditReignName(string pRealm)
    {
        if (string.IsNullOrEmpty(pRealm)) return false;
        char c = pRealm[pRealm.Length - 1];
        return c == '贼' || c == '寇' || c == '盗' || c == '匪';
    }

    /// <summary>2026-12-22：按 ReignFact 找到对应 ReignRecord（先本卷，再他卷/流寇账本）。</summary>
    private static ReignRecord FindReignRecord(ChronicleVolumeSource pSource, long pKingdomId, long pActorId, long pReignId)
    {
        try
        {
            KingdomLedger led = null;
            if (pSource != null && pSource.ledger != null && pKingdomId == pSource.kingdomId) led = pSource.ledger;
            if (led == null) LineageLedger.TryGet(pKingdomId, out led);
            if (led == null || led.records == null) return null;
            for (int i = 0; i < led.records.Count; i++)
            {
                ReignRecord r = led.records[i];
                if (r != null && r.toId == pActorId && r.reignId == pReignId) return r;
            }
        }
        catch { }
        return null;
    }

    private static bool IsBanditSource(ChronicleVolumeSource pSource)
    {
        if (pSource == null) return false;
        try
        {
            if (World.world != null && World.world.kingdoms != null)
            {
                Kingdom k = World.world.kingdoms.get(pSource.kingdomId);
                if (k != null && k.data != null && ZongFaZhiExt.States.StateKindSystem.IsBandit(k)) return true;
            }
            string dn, da;
            if (ZongFaZhiExt.States.BanditSystem.TryGetDeadAnnals(pSource.kingdomId, out dn, out da)) return true;
        }
        catch { }
        return false;
    }

    private static string BuildBanditAnnalsIfBandit(ChronicleVolumeSource pSource)
    {
        try
        {
            if (pSource == null || pSource.kingdomId <= 0L) return null;
            if (World.world == null || World.world.kingdoms == null) return null;
            Kingdom k = World.world.kingdoms.get(pSource.kingdomId);

            string ann = null;
            if (k != null && k.data != null && ZongFaZhiExt.States.StateKindSystem.IsBandit(k))
            {
                ann = string.Empty;
                try { k.data.get("ext1_bandit_annals", out ann, string.Empty); } catch { }
            }
            else
            {
                // 2026-12-20：流寇灭国后 kingdom 已注销 → 用 BanditSystem 的灭后实录缓存（同局可看）
                string dn, da;
                if (ZongFaZhiExt.States.BanditSystem.TryGetDeadAnnals(pSource.kingdomId, out dn, out da)) ann = da;
            }
            if (ann == null) return null;

            StringBuilder sb = new StringBuilder();
            sb.Append('《').Append(CountryName(pSource)).Append("》实录\n\n");
            if (string.IsNullOrEmpty(ann))
            {
                sb.Append("　　尚无可考实录。\n");
            }
            else
            {
                string[] lines = ann.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    string s = (lines[i] ?? string.Empty).Trim();
                    if (s.Length == 0) continue;
                    sb.Append("　　").Append(s).Append('\n');
                }
            }
            return sb.ToString();
        }
        catch { return null; }
    }

    internal static void ShareBiographyFacts(ChronicleVolumeSource source, ChronicleVolumeSource previous)
    {
        previous.reignFacts = source.reignFacts;
        previous.imperialReigns = source.imperialReigns;
        previous.lordships = source.lordships;
        previous.displacements = source.displacements;
        previous.deeds = source.deeds;
        previous.generalships = source.generalships;
        previous.activeGeneralshipIds = source.activeGeneralshipIds;
        previous.clans = source.clans;
        previous.chiefs = source.chiefs;
        previous.graph = source.graph;
        previous.currentLords = new Dictionary<long, long>();
    }

    internal static string BuildAnnals(ChronicleVolumeSource pSource, DynastyScope pScope, int pCurrentYear,
                                       int pOnlyDynasty = 0)
    {
        // 2026-12-20 流寇：实录走流寇视角（不写庙号谥号；从 ext1_bandit_annals 取）

        StringBuilder text = new StringBuilder();
        text.Append('《').Append(CountryName(pSource)).Append("》实录\n\n");
        List<PolityView> eligible = pSource != null && pScope == DynastyScope.Current && pOnlyDynasty <= 0
            ? RestorationContinuity.Predecessors(pSource.kingdomId, pScope) : null;
        if (pSource != null && pOnlyDynasty <= 0)
            foreach (ChronicleVolumeSource previous in pSource.predecessors)
            {
                PolityView stage = previous.polities[0];
                if (eligible != null && !eligible.Exists(p => p.kingdomId == stage.kingdomId && p.index == stage.index)) continue;
                text.Append("前承　").Append(RestorationContinuity.Label(stage)).Append('\n')
                    .Append(BuildAnnals(previous, DynastyScope.All,
                        stage.endedKnown && stage.endedYear > 0 ? stage.endedYear : pCurrentYear)).Append('\n');
            }
        if (pSource == null || pSource.ledger == null || pSource.ledger.records == null)
            return text.Append("尚无可考实录。\n").ToString();

        List<ReignRecord> all = pSource.ledger.records;
        List<ReignRecord> selected = new List<ReignRecord>();
        HashSet<ReignRecord> selectedSet = new HashSet<ReignRecord>();
        List<PolityView> polities = pSource.polities;
        List<DynastyEpoch> epochs = DynastyEpochs.Build(pSource.ledger, polities);
        DynastyEpoch current = pOnlyDynasty > 0
            ? epochs.Find(epoch => epoch.index == pOnlyDynasty)
            : epochs.Find(epoch => epoch.current);
        foreach (PolityView polity in polities)
            if (polity.restoration != null && (pScope == DynastyScope.All || (pOnlyDynasty > 0 ? polity.index == pOnlyDynasty : polity.current)))
                text.Append("　　").Append(polity.restoration.DatedText()).Append("\n\n");
        for (int i = 0; i < all.Count; i++)
        {
            ReignRecord record = all[i];
            if (record == null) continue;
            if (pScope == DynastyScope.Current && (current == null ||
                (polities.Count > 0 ? record.dynastyIndex != current.index : i < current.start || i >= current.end))) continue;
            selected.Add(record);
            selectedSet.Add(record);
        }
        if (selected.Count == 0) return text.Append("尚无可考实录。\n").ToString();

        int endYear = pSource.stage != null && pSource.stage.endedKnown && pSource.stage.endedYear > 0
            ? pSource.stage.endedYear
            : pSource.country != null && pSource.country.HasEnded() && pSource.country.EndedYear() > 0
                ? pSource.country.EndedYear() : pCurrentYear;
        // 终年推导只供无朝表的独立旧视图；真实已登记史料沿用本纪的外键与终年口径。
        bool legacy = polities.Count == 0;
        for (int i = 0; i < all.Count; i++)
        {
            ReignRecord record = all[i];
            if (record == null || !selectedSet.Contains(record)) continue;
            int ordinal = record.seq > 0 ? record.seq : i + 1;
            text.Append("第").Append(ChronicleEvents.CountText(ordinal)).Append("任　")
                .Append(PersonName(record.toName));
            if (polities.Count > 0 && (record.dynastyIndex < 1 || !polities.Exists(p => p.index == record.dynastyIndex)))
                text.Append("　朝属待考");
            text.Append('\n');
            text.Append("　　").Append(ChronicleExport.KingTitle(record, CountryName(pSource)));
            string temple = pSource.templeKingdomId > 0
                ? RestorationContinuity.Temple(pSource.templeKingdomId, pSource.templeDynastyIndex, record) : record.EffectiveTemple;
            if (!string.IsNullOrEmpty(temple)) text.Append("，庙号").Append(temple);
            text.Append("。\n");
            bool accession = record.events != null && record.events.Exists(e => e != null && e.kind == ReignEvent.ACCESSION);
            if (!accession)
            {
                text.Append("　　").Append(record.year > 0 ? ChronicleEvents.YearText(record.year) : "即位年失载")
                    .Append('，').Append(PersonName(record.toName)).Append(ChronicleExport.AccessionPhrase(record)).Append("。\n");
            }
            ChronicleExport.AppendEvents(text, false, record, ChronicleLayout.EndYear(all, i, endYear, legacy));
            text.Append('\n');
        }
        text.Append("补编\n");
        List<ChronicleEntry> supplement = ChronicleLayout.SupplementEntries(selected, endYear, legacy);
        if (supplement.Count == 0) text.Append("　　尚无可考补编。\n");
        for (int i = 0; i < supplement.Count; i++)
        {
            ChronicleEntry entry = supplement[i];
            text.Append("　　");
            if (entry.dated) text.Append(ChronicleEvents.YearText(entry.year)).Append('，');
            text.Append(entry.text).Append('\n');
        }
        return text.ToString();
    }

    internal static List<ChronicleBiography> SelectBiographies(ChronicleVolumeSource pSource, int pCurrentYear,
                                                             bool pQualifyingOnly = true)
    {
        if (pSource == null) return new List<ChronicleBiography>();
        // 2026-12-20：流寇无列传（惟实录）→ 不列任何人物（不把旧账本里的宗室/权臣/后妃列传带出来）
        if (IsBanditSource(pSource)) return new List<ChronicleBiography>();
        Dictionary<long, ChronicleBiography> people = new Dictionary<long, ChronicleBiography>();
        Dictionary<long, List<LordshipRecord>> cities = new Dictionary<long, List<LordshipRecord>>();
        Dictionary<long, List<YearSpan>> spans = new Dictionary<long, List<YearSpan>>();
        Dictionary<long, List<int>> localYears = new Dictionary<long, List<int>>();
        // 2026-12-19：被掠者两边同传——凡与原国/掠入国任一方有过被掠事实者，其全部事实（跨王国）一并入传，
        //   使原国与掠入国的《列传》内容一致（叙述视角可不同）。原：被掠者只归原国入传。
        HashSet<long> displaced = new HashSet<long>();
        foreach (DisplacementRecord dfact in pSource.displacements)
            if (dfact != null && dfact.actorId >= 0 &&
                (dfact.fromKingdomId == pSource.kingdomId || dfact.toKingdomId == pSource.kingdomId))
                displaced.Add(dfact.actorId);
        bool InScope(long pActorId, long pFactKingdomId) =>
            pFactKingdomId == pSource.kingdomId || displaced.Contains(pActorId);
        foreach (LordshipRecord fact in pSource.lordships)
        {
            if (fact == null || fact.actorId < 0 || fact.cityId < 0) continue;
            List<LordshipRecord> city;
            if (!cities.TryGetValue(fact.cityId, out city)) cities[fact.cityId] = city = new List<LordshipRecord>();
            city.Add(fact); // 落表顺序就是任职先后；缺年不能重排到旁边再越过。
            if (!InScope(fact.actorId, fact.kingdomId) || !WithinStage(pSource, fact.year)) continue;
            Person(people, fact.actorId, fact.actorName).lordships.Add(fact);
            AddLocalYear(localYears, fact.actorId, fact.year);
        }
        foreach (List<LordshipRecord> city in cities.Values)
            for (int i = 0; i < city.Count; i++)
            {
                LordshipRecord fact = city[i];
                if (!InScope(fact.actorId, fact.kingdomId) || fact.year <= 0) continue;
                int start = fact.year;
                int end = -1;
                if (i + 1 < city.Count) end = city[i + 1].year;
                else
                {
                    long actor;
                    if (pSource.currentLords.TryGetValue(fact.cityId, out actor) && actor == fact.actorId
                        && pCurrentYear >= fact.year && pCurrentYear < int.MaxValue) end = pCurrentYear + 1;
                }
                if (end <= fact.year) continue;
                if (pSource.stage != null)
                    start = Math.Max(start, pSource.stage.foundedYear > 0 ? pSource.stage.foundedYear : pSource.stage.firstSeenYear);
                if (pSource.stage != null && pSource.stage.endedKnown && pSource.stage.endedYear > 0)
                    end = Math.Min(end, pSource.stage.endedYear + 1);
                if (end <= start) continue;
                ChronicleBiography governor = Person(people, fact.actorId, fact.actorName);
                if (!governor.lordships.Contains(fact)) governor.lordships.Add(fact);
                AddLocalYear(localYears, fact.actorId, start);
                List<YearSpan> actorSpans;
                if (!spans.TryGetValue(fact.actorId, out actorSpans)) spans[fact.actorId] = actorSpans = new List<YearSpan>();
                actorSpans.Add(new YearSpan { start = start, end = end });
            }
        foreach (GeneralshipRecord fact in pSource.generalships)
        {
            if (fact == null || fact.actorId < 0 || !InScope(fact.actorId, fact.kingdomId) ||
                !WithinStage(pSource, fact.startYear)) continue;
            ChronicleBiography officer = Person(people, fact.actorId, fact.actorName);
            if (!officer.generalships.Exists(item => item != null && item.id == fact.id))
                officer.generalships.Add(fact);
            if (pSource.activeGeneralshipIds.Contains(fact.id)) officer.activeGeneralshipIds.Add(fact.id);
            AddLocalYear(localYears, fact.actorId, fact.startYear);
        }
        // 2026-12-16 晚：被掠者入传（归原国；原国失载则归掠入国）
        foreach (DisplacementRecord fact in pSource.displacements)
        {
            if (fact == null || fact.actorId < 0) continue;
            // 2026-12-19：两边同传——原国与掠入国都收该被掠者的全部被掠事实（内容一致）。
            if (!displaced.Contains(fact.actorId)) continue;
            Person(people, fact.actorId, fact.actorName).displacements.Add(fact);
            AddLocalYear(localYears, fact.actorId, fact.year);
        }
        // 2026-12-18：人物事迹（扩展模块主事者：修官道/引种/掠劫/筑据点/置殖民地/迁都…）→ 入传（归主事时所在国）
        foreach (DeedRecord fact in pSource.deeds)
        {
            if (fact == null || fact.actorId < 0 || string.IsNullOrEmpty(fact.text)) continue;
            if (!InScope(fact.actorId, fact.kingdomId) || !WithinStage(pSource, fact.year)) continue;
            Person(people, fact.actorId, fact.actorName).deeds.Add(fact);
            AddLocalYear(localYears, fact.actorId, fact.year);
        }
        // 2026-12-22：本卷列传「有份的人」= 已因太守/都尉/被掠/事迹入册的 ＋ 本国账本历任国王 ＋ 本国皇帝 ＋ 宗子
        //   （后面几类在君纪循环之后才入 people → 先预算好集合，免得他们「非本国」的国王任期漏掉）
        HashSet<long> connected = new HashSet<long>(people.Keys);
        try
        {
            if (pSource.ledger != null && pSource.ledger.records != null)
                for (int ci = 0; ci < pSource.ledger.records.Count; ci++)
                {
                    ReignRecord rr0 = pSource.ledger.records[ci];
                    if (rr0 != null && rr0.toId >= 0) connected.Add(rr0.toId);
                }
            if (pSource.imperialReigns != null)
                for (int ci = 0; ci < pSource.imperialReigns.Count; ci++)
                {
                    ReignFact rf0 = pSource.imperialReigns[ci];
                    if (rf0 != null && rf0.kingdomId == pSource.kingdomId && rf0.actorId >= 0) connected.Add(rf0.actorId);
                }
            // 2026-12-22 修：不要把「全图所有宗子」都算 connected —— chief 档案是全世界共用的，
            //   别国的大宗子若在本国毫无事迹/职任，就会被错收进本国列传（只见其别国国王任期）→「看不出来跟本国有啥关系」。
            //   宗子要入传，由下面 chiefs 循环按 CountryDuring(localYears, term) 判定；届时的王任由末尾二次补录。
        }
        catch { }
        Dictionary<long, int> kingTerms = new Dictionary<long, int>();
        Dictionary<long, int> banditTerms = new Dictionary<long, int>();   // 2026-12-22：贼首任数（与国王分开计）
        HashSet<string> factKeys = new HashSet<string>();
        foreach (ReignFact fact in pSource.reignFacts)
        {
            if (fact == null || fact.actorId < 0) continue;
            string key = fact.reignId >= 0 ? "r" + fact.reignId : "k" + fact.kingdomId + "|" + fact.actorId + "|" + fact.year;
            if (!factKeys.Add(key)) continue;
            ReignRecord record = FindReignRecord(pSource, fact.kingdomId, fact.actorId, fact.reignId);
            bool banditReign = record != null && IsBanditReignName(record.realm);
            if (banditReign)
            {
                int bc; banditTerms.TryGetValue(fact.actorId, out bc); banditTerms[fact.actorId] = bc + 1;
            }
            else
            {
                int count; kingTerms.TryGetValue(fact.actorId, out count); kingTerms[fact.actorId] = count + 1;
            }
            // 2026-12-22：贼首（流寇王）的君纪也进他后来所在国的列传（招安方 / 流寇建国后的本国）——
            //   按「为X贼首」写、带在位年；不再落成「曾任国王」+「正文失载」。
            // 2026-12-22 用户定：曾任国王的「国王时事迹」即使非本国也写进本传 —— 只要此人已因其他事实入本卷列传（太守/都尉/事迹/被掠/宗子…）
            bool knownPerson = connected.Contains(fact.actorId);
            if ((InScope(fact.actorId, fact.kingdomId) || banditReign || knownPerson) && WithinStage(pSource, fact.year))
            {
                AddLocalYear(localYears, fact.actorId, fact.year);
                if (record != null)
                {
                    // 2026-12-19：被掠者在他国为王的君纪也进本传（原国/掠入国同文）。
                    ChronicleBiography rb = Person(people, fact.actorId, record.toName);
                    if (!rb.reigns.Contains(record)) rb.reigns.Add(record);
                    if (fact.kingdomId != pSource.kingdomId && !rb.reignSources.ContainsKey(record))
                        rb.reignSources[record] = ReadSource(fact.kingdomId, true);
                }
            }
        }
        if (pSource.ledger != null && pSource.ledger.records != null)
            foreach (ReignRecord record in pSource.ledger.records)
                if (record != null && record.toId >= 0)
                    Person(people, record.toId, record.toName).reigns.Add(record);
        HashSet<long> emperors = new HashSet<long>();
        foreach (ReignFact fact in pSource.imperialReigns)
        {
            if (fact == null || fact.actorId < 0) continue;
            emperors.Add(fact.actorId);
            if (fact.kingdomId == pSource.kingdomId && WithinStage(pSource, fact.year)) Person(people, fact.actorId, NameFromReign(pSource, fact.actorId));
        }
        HashSet<long> roots = new HashSet<long>();
        foreach (ClanRecord clan in pSource.clans)
            if (clan != null && clan.foundedKnown && clan.foundedYear > 0 && clan.founderId >= 0 && clan.parentClanId < 0)
                roots.Add(clan.clanId);
        foreach (ClanChiefTerm term in pSource.chiefs)
        {
            if (term == null || term.chiefId < 0 || term.accession != "合法宗子" || !roots.Contains(term.clanId)
                || term.startYear <= 0 || !CountryDuring(localYears, term)) continue;
            Person(people, term.chiefId, term.chiefName).chiefs.Add(term);
        }
        // 2026-12-22：二次补录 —— 上面各循环（宗子 / 本国账本诸王 / 皇帝）加进来的「本卷有份的人」，
        //   其别国国王任期也要进君纪（一次循环时这些人还没进 people）。
        //   只给已经在 people 里的人补，绝不因为「别国做过王」把无关的人拉进本卷列传。
        foreach (ReignFact fact in pSource.reignFacts)
        {
            if (fact == null || fact.actorId < 0) continue;
            ChronicleBiography rb;
            if (!people.TryGetValue(fact.actorId, out rb) || rb == null) continue;
            if (!WithinStage(pSource, fact.year)) continue;
            ReignRecord record = FindReignRecord(pSource, fact.kingdomId, fact.actorId, fact.reignId);
            if (record == null) continue;
            if (!rb.reigns.Contains(record)) rb.reigns.Add(record);
            if (fact.kingdomId != pSource.kingdomId && !rb.reignSources.ContainsKey(record))
                rb.reignSources[record] = ReadSource(fact.kingdomId, true);
            AddLocalYear(localYears, fact.actorId, fact.year);
        }
        List<ChronicleBiography> result = new List<ChronicleBiography>();
        foreach (ChronicleBiography person in people.Values)
        {
            kingTerms.TryGetValue(person.actorId, out person.kingTerms);
            int bterms; banditTerms.TryGetValue(person.actorId, out bterms); person.banditTerms = bterms;
            person.imperial = emperors.Contains(person.actorId);
            List<YearSpan> actorSpans;
            if (spans.TryGetValue(person.actorId, out actorSpans)) person.governorSpans.AddRange(actorSpans);
            foreach (ReignRecord reign in person.reigns)
                if (!person.reignSources.ContainsKey(reign)) person.reignSources[reign] = pSource;
            string royal = NameFromReign(pSource, person.actorId);
            if (!string.IsNullOrEmpty(royal)) person.name = royal;
            else if (string.IsNullOrEmpty(person.name)) person.name = ActorName(pSource, person.actorId);
            result.Add(person);
        }
        foreach (ChronicleVolumeSource previous in pSource.predecessors)
        {
            ShareBiographyFacts(pSource, previous);
            int end = previous.stage != null && previous.stage.endedKnown && previous.stage.endedYear > 0
                ? previous.stage.endedYear : pCurrentYear;
            foreach (ChronicleBiography earlier in SelectBiographies(previous, end, false))
            {
                ChronicleBiography person = result.Find(p => p.actorId == earlier.actorId);
                if (person == null) { result.Add(earlier); continue; }
                person.imperial |= earlier.imperial;
                person.kingTerms = Math.Max(person.kingTerms, earlier.kingTerms);
                person.banditTerms = Math.Max(person.banditTerms, earlier.banditTerms);
                person.governorSpans.AddRange(earlier.governorSpans);
                person.reigns.AddRange(earlier.reigns);
                person.lordships.AddRange(earlier.lordships);
                person.displacements.AddRange(earlier.displacements);
                person.deeds.AddRange(earlier.deeds);
                foreach (GeneralshipRecord generalship in earlier.generalships)
                    if (!person.generalships.Exists(item => item != null && item.id == generalship.id))
                        person.generalships.Add(generalship);
                foreach (long activeId in earlier.activeGeneralshipIds) person.activeGeneralshipIds.Add(activeId);
                foreach (ClanChiefTerm chief in earlier.chiefs)
                    if (!person.chiefs.Contains(chief)) person.chiefs.Add(chief);
                foreach (var pair in earlier.reignSources) person.reignSources[pair.Key] = pair.Value;
            }
        }
        foreach (ChronicleBiography person in result)
        {
            // 2026-12-18 晚：实职年数 = 各任年数之和（与治绩里逐条「为X城太守」一一对得上）。
            //   原用 UnionYears（并集）→ 旧档一人兼两城（据点太守漏判造成）时并集 < 各任之和 → 对不上；
            //   根因已另修（CollectCandidates 全图现役太守排除）。这里按「历任合计」口径，保证 列表=年数。
            int gy = 0;
            for (int gi = 0; gi < person.governorSpans.Count; gi++)
            {
                YearSpan gs = person.governorSpans[gi];
                if (gs != null && gs.end > gs.start) gy += gs.end - gs.start;
            }
            person.governorYears = gy;
        }
        // 2026-12-19：取消列传门槛 + 取消 100 人上限（用户：列传不全）。
        //   旧：只收 imperial / kingTerms≥2 / governorYears≥20 / 有都尉·遭际·事迹者；且每国最多 100 人。
        //   实测 389 年局：夏国 471 有据者 → 仅 100 人入传；姒国 162 → 100；另 112/52 人因 governorYears<20 且无事迹被剔除；
        //   都尉/大宗子/一任国王 也常被门槛误伤（大宗子 / 单任国王 原不在准入条件里）。
        //   现在：凡入 people 者（有实职/都尉/宗子/事迹/遭际/在位等任一事实）全收；不再截断。
        //   只保留排序（帝王 → 任数 → 太守年数 → 事迹数 → id）。
        result.Sort(delegate(ChronicleBiography a, ChronicleBiography b)
        {
            int cmp = b.imperial.CompareTo(a.imperial);
            if (cmp == 0) cmp = (b.kingTerms + b.banditTerms).CompareTo(a.kingTerms + a.banditTerms);
            if (cmp == 0) cmp = b.governorYears.CompareTo(a.governorYears);
            if (cmp == 0) cmp = (b.deeds != null ? b.deeds.Count : 0).CompareTo(a.deeds != null ? a.deeds.Count : 0);
            return cmp != 0 ? cmp : a.actorId.CompareTo(b.actorId);
        });
        return result;
    }

    private static bool WithinStage(ChronicleVolumeSource source, int year) => source.stage == null ||
        year > 0 && year >= (source.stage.foundedYear > 0 ? source.stage.foundedYear : source.stage.firstSeenYear) &&
        (!source.stage.endedKnown || source.stage.endedYear <= 0 || year <= source.stage.endedYear);

    /// <summary>名录：某国入传人物（宪法 10.11.5），供列传页先出人名录、点选再成篇。</summary>
    internal static List<ChronicleBiography> Biographies(long pKingdomId)
    {
        return SelectBiographies(ReadSource(pKingdomId, true), Date.getCurrentYear());
    }

    /// <summary>一人一传（宪法 10.11.7）：只成此篇，余人不解析；不落盘，重复调用逐字相同。</summary>
    internal static string BuildBiography(long pKingdomId, long pActorId, int pCasualtyFactor = 1)
    {
        return BuildBiography(ReadSource(pKingdomId, true), pActorId, Date.getCurrentYear(), pCasualtyFactor);
    }

    internal static string BuildBiography(ChronicleVolumeSource pSource, long pActorId, int pCurrentYear,
                                          int pCasualtyFactor = 1)
    {
        if (pSource == null) return "尚无可考列传。";
        if (IsBanditSource(pSource)) return "流寇无列传，事迹散见《实录》。";
        List<ChronicleBiography> people = SelectBiographies(pSource, pCurrentYear);
        for (int i = 0; i < people.Count; i++)
            if (people[i].actorId == pActorId) return BuildChapter(pSource, people[i], pCasualtyFactor);
        return "尚无可考列传。";
    }

    /// <summary>名录一行的身份摘要：只列确实成立的身份，不写门第与推测。</summary>
    internal static string BiographySummary(ChronicleBiography pPerson, long pHomeKingdomId = -1)
    {
        if (pPerson == null) return string.Empty;
        List<string> parts = new List<string>();
        if (pPerson.imperial) parts.Add("曾称帝");
        if (pPerson.banditTerms >= 2) parts.Add("历" + ChronicleEvents.CountText(pPerson.banditTerms) + "任贼首");
        else if (pPerson.banditTerms == 1) parts.Add("曾为贼首");
        // 2026-12-22 用户：别国国王要标哪国 —— 非本国的王任，摘要带国名（「曾任越国王」/「曾任国王（别国：越）」）
        int foreignKingTerms = 0;
        List<string> foreignKingCountries = new List<string>();
        try
        {
            if (pPerson.reigns != null && pHomeKingdomId >= 0)
                for (int i = 0; i < pPerson.reigns.Count; i++)
                {
                    ReignRecord rr = pPerson.reigns[i];
                    if (rr == null || IsBanditReignName(rr.realm)) continue;
                    ChronicleVolumeSource osrc;
                    if (!pPerson.reignSources.TryGetValue(rr, out osrc) || osrc == null) continue;
                    if (osrc.kingdomId == pHomeKingdomId) continue;
                    foreignKingTerms++;
                    string cn = CountryName(osrc);
                    if (cn.Length > 0 && !foreignKingCountries.Contains(cn)) foreignKingCountries.Add(cn);
                }
        }
        catch { }
        string fk = foreignKingCountries.Count > 0 ? string.Join("、", foreignKingCountries.ToArray()) : string.Empty;
        if (pPerson.kingTerms >= 2)
        {
            if (fk.Length > 0 && foreignKingTerms >= pPerson.kingTerms) parts.Add("历" + ChronicleEvents.CountText(pPerson.kingTerms) + "任" + fk + "国王");
            else if (fk.Length > 0) parts.Add("历" + ChronicleEvents.CountText(pPerson.kingTerms) + "任国王（别国：" + fk + "）");
            else parts.Add("历" + ChronicleEvents.CountText(pPerson.kingTerms) + "任国王");
        }
        else if (pPerson.kingTerms == 1)
        {
            if (fk.Length > 0 && foreignKingTerms >= 1) parts.Add("曾任" + fk + "国王");
            else if (fk.Length > 0) parts.Add("曾任国王（别国：" + fk + "）");
            else parts.Add("曾任国王");
        }
        if (pPerson.chiefs != null && pPerson.chiefs.Count > 0)
            parts.Add("大宗子" + ChronicleEvents.CountText(pPerson.chiefs.Count) + "任");
        if (pPerson.governorYears > 0) parts.Add("太守实职" + ChronicleEvents.CountText(pPerson.governorYears) + "年");
        if (pPerson.generalships != null && pPerson.generalships.Count > 0)
            parts.Add("都尉任职" + ChronicleEvents.CountText(pPerson.generalships.Count) + "任");
        if (pPerson.lordships != null && pPerson.lordships.Count > 0 && !string.IsNullOrEmpty(pPerson.lordships[0].cityName))
            parts.Add(pPerson.lordships[0].cityName + "太守");
        if (pPerson.displacements != null && pPerson.displacements.Count > 0) parts.Add("曾为所掠");
        if (pPerson.deeds != null && pPerson.deeds.Count > 0) parts.Add("有事迹");
        return string.Join("·", parts.ToArray());
    }

    /// <summary>导出整本列传：与页内单人成篇同一构建器，体例不许分叉（宪法 10.11.7）。</summary>
    internal static string BuildBiographies(ChronicleVolumeSource pSource, int pCurrentYear,
                                           int pCasualtyFactor = 1)
    {
        // 2026-12-20：流寇无列传（D11 王不列传只实录）→ 明说无列传，不把旧账本里的宗法列传带出来
        if (IsBanditSource(pSource)) return "《" + CountryName(pSource) + "》列传\n\n流寇无列传，事迹散见《实录》。\n";
        StringBuilder text = new StringBuilder();
        text.Append('《').Append(CountryName(pSource)).Append("》列传\n\n");
        List<ChronicleBiography> people = SelectBiographies(pSource, pCurrentYear);
        if (people.Count == 0) return text.Append("尚无可考列传。\n").ToString();
        for (int i = 0; i < people.Count; i++)
        {
            if (i > 0) text.Append('\n');
            text.Append(BuildChapter(pSource, people[i], pCasualtyFactor));
        }
        return text.ToString();
    }

    /// <summary>
    /// 一人一节（宪法 10.11.6）：起家、治绩、君纪、终局、后事五段，段序固定；
    /// 某段无可证事实整段不出，不写占位句，也不为凑段补事实。
    /// </summary>
    internal static string BuildChapter(ChronicleVolumeSource pSource, ChronicleBiography pPerson,
                                        int pCasualtyFactor = 1)
    {
        string name = PersonName(pPerson.name);
        List<ReignRecord> reigns = SortedReigns(pPerson.reigns);
        List<DatedLine> lines = new List<DatedLine>();
        List<string> top = new List<string>();
        List<string> tail = new List<string>();
        int factor = pCasualtyFactor > 0 ? pCasualtyFactor : 1;

        ReignEntries(pSource, pPerson, name, reigns, factor, lines, top);
        RuleEntries(pPerson, name, lines, tail);
        DeedEntries(pSource, pPerson, name, lines);
        DisplacementEntries(pSource, pPerson, name, lines);
        EndingEntries(pSource, pPerson, name, reigns, lines, tail);
        AftermathEntries(pSource, pPerson, tail);
        AgeLine(pSource, pPerson, reigns, tail);   // 2026-12-22：列传末尾写「终年X岁」

        // 2026-12-20 用户定：列传**完全按时间排序**（不再分「治绩/事迹/遭际/君纪/终局」段）。
        //   有年者按年升序；同年按 phase（君纪→治绩→事迹→遭际→终局）再按落表顺序；无年者殿后。
        lines.Sort(delegate (DatedLine a, DatedLine b)
        {
            int ya = a.year > 0 ? a.year : int.MaxValue;
            int yb = b.year > 0 ? b.year : int.MaxValue;
            if (ya != yb) return ya.CompareTo(yb);
            if (a.phase != b.phase) return a.phase.CompareTo(b.phase);
            return a.order.CompareTo(b.order);
        });
        // 同年里「众推」须在即位前、宣战须在军费不继逃兵前；只纠这两类明确倒序。
        ChronicleOrdering.RepairSameYear(lines, e => e.year, e => e.text);

        StringBuilder text = new StringBuilder();
        text.Append(name).Append("传\n\n");
        string origin = OriginLine(pSource, pPerson);
        if (origin.Length > 0) text.Append(origin);
        if (top.Count > 0)
        {
            if (text.Length > 0) text.Append('\n');
            for (int i = 0; i < top.Count; i++) AppendSentence(text, top[i]);
        }

        StringBuilder body = new StringBuilder();
        // 2026-12-23 用户：「列传里很多事迹莫名其妙地不标注时间」——原来同年只首条冠年，后一条起裸奔（如「从军，入「…」」「解甲离军…」）。
        //   改为：**每条带年条目都冠年**（与国史每条都写年一致），不再靠上文猜年份；无年条目仍带其失载前缀。
        for (int i = 0; i < lines.Count; i++)
        {
            DatedLine e = lines[i];
            if (e.year > 0) AppendSentence(body, ChronicleEvents.YearText(e.year) + "，" + e.text);
            else AppendSentence(body, e.text);
        }
        if (body.Length > 0)
        {
            if (text.Length > 0) text.Append('\n');
            text.Append(body);
        }
        if (tail.Count > 0)
        {
            if (text.Length > 0) text.Append('\n');
            for (int i = 0; i < tail.Count; i++) AppendSentence(text, tail[i]);
        }
        return text.ToString();
    }

    private const int PHASE_REIGN = 0;
    private const int PHASE_OFFICE = 1;
    private const int PHASE_DEED = 2;
    private const int PHASE_DISP = 3;
    private const int PHASE_END = 4;

    /// <summary>2026-12-20：入一条带年传记句。pYear>0 → 存正文（渲染时按年变才冠年）；pYear<=0 → 正文前拼 pUnknownPrefix。</summary>
    private static void AddEntry(List<DatedLine> pOut, int pYear, int pPhase, string pBody, string pUnknownPrefix = "")
    {
        if (string.IsNullOrEmpty(pBody)) return;
        string body = pBody;
        while (body.Length > 0 && body[body.Length - 1] == '。') body = body.Substring(0, body.Length - 1);
        if (body.Length == 0) return;
        string text = pYear > 0 ? body + "。" : (pUnknownPrefix ?? string.Empty) + body + "。";
        pOut.Add(new DatedLine { year = pYear > 0 ? pYear : 0, order = pOut.Count, phase = pPhase, text = text });
    }


    private static void AddBlock(List<string> pBlocks, string pBlock)
    {
        if (!string.IsNullOrEmpty(pBlock)) pBlocks.Add(pBlock);
    }

    /// <summary>起家：姓名、族属、父、世次，只写有据项。</summary>
    private static string OriginLine(ChronicleVolumeSource pSource, ChronicleBiography pPerson)
    {
        string clan = ClanOf(pSource, pPerson);
        string father = string.Empty;
        int generation = 0;
        KinNode self;
        if (pSource.graph != null && pSource.graph.TryGet(pPerson.actorId, out self))
        {
            generation = self.generation;
            KinNode parent;
            if (self.father > 0 && pSource.graph.TryGet(self.father, out parent) && !string.IsNullOrEmpty(parent.name))
                father = parent.name.Trim();
        }
        if (clan.Length == 0 && father.Length == 0 && generation <= 0) return string.Empty;

        StringBuilder line = new StringBuilder(PersonName(pPerson.name));
        if (clan.Length > 0) line.Append('，').Append(clan).Append("人");
        if (father.Length > 0) line.Append('，').Append(father).Append("之子");
        if (generation > 0) line.Append("，第").Append(ChronicleEvents.CountText(generation)).Append("世");
        line.Append('。');

        StringBuilder text = new StringBuilder();
        AppendSentence(text, line.ToString());
        return text.ToString();
    }

    /// <summary>族属：只取账本里该人物确实挂过的氏族名，取不到就空着。</summary>
    private static string ClanOf(ChronicleVolumeSource pSource, ChronicleBiography pPerson)
    {
        string name = string.Empty;
        List<ReignRecord> reigns = SortedReigns(pPerson.reigns);
        for (int i = 0; i < reigns.Count && name.Length == 0; i++) name = reigns[i].clanName;
        if (name.Length == 0 && pPerson.chiefs != null)
            for (int i = 0; i < pPerson.chiefs.Count && name.Length == 0; i++)
                if (pPerson.chiefs[i] != null) name = pPerson.chiefs[i].clanName;
        if (name.Length == 0 && pSource.clans != null)
        {
            for (int i = 0; i < pSource.clans.Count && name.Length == 0; i++)
                if (pSource.clans[i] != null && pSource.clans[i].founderId == pPerson.actorId)
                    name = pSource.clans[i].Name();
        }
        return name == null ? string.Empty : name.Trim();
    }

    /// <summary>治绩：太守、都尉任职与合法宗子任期（2026-12-20 改为入时间线 entries，不再单独成段）。</summary>
    private static void RuleEntries(ChronicleBiography pPerson, string pName,
                                    List<DatedLine> pOut, List<string> pTail)
    {
        if (pPerson.lordships != null)
        {
            List<LordshipRecord> lordships = new List<LordshipRecord>(pPerson.lordships);
            lordships.RemoveAll(fact => fact == null);
            lordships.Sort(CompareLordship);
            HashSet<string> seenLordship = new HashSet<string>();
            for (int i = 0; i < lordships.Count; i++)
            {
                string city = string.IsNullOrEmpty(lordships[i].cityName) ? "失载之城" : lordships[i].cityName;
                if (!seenLordship.Add(lordships[i].year + "|" + city)) continue;
                AddEntry(pOut, lordships[i].year, PHASE_OFFICE, pName + "为" + city + "太守", "受任年失载，");
            }
        }
        if (pPerson.chiefs != null)
        {
            List<ClanChiefTerm> chiefs = new List<ClanChiefTerm>(pPerson.chiefs);
            chiefs.RemoveAll(term => term == null);
            chiefs.Sort((a, b) => a.startYear.CompareTo(b.startYear));
            for (int i = 0; i < chiefs.Count; i++)
            {
                string clan = string.IsNullOrEmpty(chiefs[i].clanName) ? "族名失载之" : chiefs[i].clanName;
                AddEntry(pOut, chiefs[i].startYear, PHASE_OFFICE, pName + "为" + clan + "大宗子", "受任年失载，");
            }
        }
        if (pPerson.generalships != null)
        {
            List<GeneralshipRecord> generalships = new List<GeneralshipRecord>(pPerson.generalships);
            generalships.RemoveAll(term => term == null);
            generalships.Sort((a, b) => a.startYear.CompareTo(b.startYear));
            for (int i = 0; i < generalships.Count; i++)
            {
                GeneralshipRecord term = generalships[i];
                string army = string.IsNullOrEmpty(term.armyName) ? "军名失载之" : term.armyName;
                string line = pName + "为" + army + "都尉";
                if (term.endYear > 0 && (term.startYear <= 0 || term.endYear >= term.startYear))
                    line += "，至" + ChronicleEvents.YearText(term.endYear) + GeneralshipEndText(term.endKind);
                else if (term.endYear < 0 && pPerson.activeGeneralshipIds.Contains(term.id))
                    line += "，仍在任";
                else if (term.endYear < 0) line += "，任期终年失载";
                line += "，" + GeneralshipMeritText(term);
                AddEntry(pOut, term.startYear, PHASE_OFFICE, line, "受任年失载，");
            }
        }
        if (pPerson.governorYears > 0)
            pTail.Add("本国太守实职可考凡" + ChronicleEvents.CountText(pPerson.governorYears) + "年。");
    }


    private static string GeneralshipEndText(string pEndKind)
    {
        switch (pEndKind)
        {
            case GeneralshipEndKind.DiedInBattle: return "，战殁";
            case GeneralshipEndKind.DiedOther: return "，卒";
            case GeneralshipEndKind.Disbanded: return "，军团裁撤";
            case GeneralshipEndKind.Left: return "，离任";
            default: return "，任终";
        }
    }

    private static string GeneralshipMeritText(GeneralshipRecord pTerm)
    {
        bool known = pTerm != null && pTerm.statsKnown;
        if (!known) return "本人战绩失载";
        bool strict = pTerm.meritRuleVersion >= MeritHallRules.RuleVersion
            && pTerm.meritCollectionVersion >= MeritCoverageCore.CollectionVersion;
        int kills = strict ? pTerm.strictWarriorKills : pTerm.kills;
        int captains = strict ? pTerm.strictCaptainsSlain : pTerm.captainsSlain;
        List<string> parts = new List<string>();
        if (kills > 0) parts.Add("斩敌" + ChronicleEvents.CountText(kills));
        if (captains > 0) parts.Add("斩将" + ChronicleEvents.CountText(captains));
        if (pTerm.kingsSlain > 0) parts.Add("斩王" + ChronicleEvents.CountText(pTerm.kingsSlain));
        if (pTerm.leadersSlain > 0) parts.Add("斩城主" + ChronicleEvents.CountText(pTerm.leadersSlain));
        return parts.Count > 0 ? string.Join("，", parts.ToArray()) : "本任未录斩获";
    }

    /// <summary>
    /// 2026-12-18：旧档 office 事迹文案归一 + 去重。
    ///   · 旧「任X城太守 / 为X城土官」= 任官 → 与治绩段「为X城太守」重复 → 丢；
    ///   · 旧「为X城太守九年，任满离任」→「守X城九年，任满离任」；
    ///   · 旧「…迁任/左迁X城太守」→ 去句尾「太守」；
    ///   · 旧「为X城太守，连…罢」/「…削流为土…」→ 去「为X城太守，」；
    ///   · 旧「为X城土官，改土归流，…」→「改土归流，…」。
    /// 新写入的文案已是新格式（不再含「为X城太守」），此函数幂等。
    /// </summary>
    private static string NormalizeDeedText(string pText, out bool pDrop)
    {
        pDrop = false;
        string t = (pText ?? string.Empty).Trim();
        if (t.Length == 0) { pDrop = true; return t; }
        if ((t.StartsWith("任") && t.EndsWith("太守")) || (t.StartsWith("为") && t.EndsWith("土官"))) { pDrop = true; return t; }
        const string tail = "太守九年，任满离任";
        if (t.StartsWith("为") && t.EndsWith(tail))
            return "守" + t.Substring(1, t.Length - 1 - tail.Length) + "九年，任满离任";
        if (t.EndsWith("太守") && (t.IndexOf("迁任", StringComparison.Ordinal) >= 0 || t.IndexOf("左迁", StringComparison.Ordinal) >= 0))
            return t.Substring(0, t.Length - 2);
        if (t.StartsWith("为") && t.IndexOf("太守，", StringComparison.Ordinal) >= 0
            && (t.EndsWith("罢") || t.EndsWith("仍为土官")))
        {
            int k = t.IndexOf("太守，", StringComparison.Ordinal);
            return t.Substring(k + 3);
        }
        if (t.StartsWith("为") && t.IndexOf("改土归流", StringComparison.Ordinal) >= 0)
        {
            string s = t.Substring(t.IndexOf("改土归流", StringComparison.Ordinal));
            return s == "改土归流，卸任" ? "改土归流，卸土官任" : s;
        }
        return t;
    }

    /// <summary>事迹（2026-12-20 改为入时间线 entries）：扩展模块记的人物功业；一年一句，按年升序；只写有据项。</summary>
    private static void DeedEntries(ChronicleVolumeSource pSource, ChronicleBiography pPerson, string pName, List<DatedLine> pOut)
    {
        if (pPerson.deeds == null || pPerson.deeds.Count == 0) return;
        List<DeedRecord> list = new List<DeedRecord>();
        HashSet<string> seenDeedText = new HashSet<string>();
        for (int i = 0; i < pPerson.deeds.Count; i++)
        {
            DeedRecord d0 = pPerson.deeds[i];
            if (d0 == null || string.IsNullOrEmpty(d0.text)) continue;
            bool drop0;
            string nt = NormalizeDeedText(d0.text, out drop0);
            if (drop0 || nt.Length == 0) continue;
            if (!seenDeedText.Add(nt)) continue;   // 旧档重复（如满任原地复任的同一句 多次）
            list.Add(new DeedRecord { year = d0.year, text = nt });
        }
        if (list.Count == 0) return;
        // 稳定按年排序（同年保持落表顺序；List.Sort 不稳定）
        for (int i = 1; i < list.Count; i++)
        {
            DeedRecord cur = list[i];
            int j = i - 1;
            while (j >= 0 && list[j].year > cur.year) { list[j + 1] = list[j]; j--; }
            list[j + 1] = cur;
        }
        for (int i = 0; i < list.Count; i++)
        {
            DeedRecord d = list[i];
            string body = d.text.Trim();
            while (body.Length > 0 && (body[body.Length - 1] == '。' || body[body.Length - 1] == '；')) body = body.Substring(0, body.Length - 1);
            if (body.Length == 0) continue;
            AddEntry(pOut, d.year, PHASE_DEED, pName + body);
        }
    }


    /// <summary>遭际（2026-12-20 改为入时间线 entries）：被掠事实，一年一句，按年升序；只写有据项。</summary>
    private static void DisplacementEntries(ChronicleVolumeSource pSource, ChronicleBiography pPerson, string pName, List<DatedLine> pOut)
    {
        if (pPerson.displacements == null || pPerson.displacements.Count == 0) return;
        List<DisplacementRecord> list = new List<DisplacementRecord>();
        for (int i = 0; i < pPerson.displacements.Count; i++)
            if (pPerson.displacements[i] != null) list.Add(pPerson.displacements[i]);
        if (list.Count == 0) return;
        // 稳定按年排序（同年保持落表顺序）
        for (int i = 1; i < list.Count; i++)
        {
            DisplacementRecord cur = list[i];
            int j = i - 1;
            while (j >= 0 && list[j].year > cur.year) { list[j + 1] = list[j]; j--; }
            list[j + 1] = cur;
        }
        for (int i = 0; i < list.Count; i++)
        {
            DisplacementRecord d = list[i];
            string by = string.IsNullOrEmpty(d.toKingdomName) ? "兵" : d.toKingdomName.Trim();
            string line = pName + "为" + by + "所掠";
            bool hasFrom = !string.IsNullOrEmpty(d.fromCityName);
            bool hasTo = !string.IsNullOrEmpty(d.toCityName);
            if (hasFrom && hasTo) line += "，自" + d.fromCityName.Trim() + "徙于" + d.toCityName.Trim();
            else if (hasFrom) line += "，自" + d.fromCityName.Trim() + "徙出";
            else if (hasTo) line += "，徙于" + d.toCityName.Trim();
            // 2026-12-19：被掠前有职位者——因掠失职/失位（王位 / 某城太守 / 某城都尉）。
            if (!string.IsNullOrEmpty(d.lostTitle)) line += "，失" + d.lostTitle.Trim();
            AddEntry(pOut, d.year, PHASE_DISP, line);
        }
    }


    /// <summary>君纪（2026-12-20 改为入时间线 entries）：每任即位来路、在位年数，及任内城疆民兵与战损；数据行句式与本纪「疆域」行相异。</summary>
    private static void ReignEntries(ChronicleVolumeSource pSource, ChronicleBiography pPerson, string pName,
                                     List<ReignRecord> pReigns, int pCasualtyFactor,
                                     List<DatedLine> pOut, List<string> pTop)
    {
        if (pPerson.imperial) pTop.Add("曾称帝。");
        int banditCount = 0;
        for (int i = 0; i < pReigns.Count; i++)
            if (pReigns[i] != null && IsBanditReignName(pReigns[i].realm)) banditCount++;
        int kingCount = pReigns.Count - banditCount;
        int missing = pPerson.kingTerms - kingCount;
        if (missing > 0)
            pTop.Add("历国王" + ChronicleEvents.CountText(pPerson.kingTerms) + "任，其"
                + ChronicleEvents.CountText(missing) + "任正文失载。");
        int missingBandit = pPerson.banditTerms - banditCount;
        if (missingBandit > 0)
            pTop.Add("历贼首" + ChronicleEvents.CountText(pPerson.banditTerms) + "任，其"
                + ChronicleEvents.CountText(missingBandit) + "任正文失载。");
        if (missing > 0 || missingBandit > 0)
        {
            try { UnityEngine.Debug.Log("[宗法制·天下] Chronicle: 君纪失载 [" + pName + "] 国王 " + kingCount + "/" + pPerson.kingTerms + " 贼首 " + banditCount + "/" + pPerson.banditTerms); } catch { }
        }
        for (int i = 0; i < pReigns.Count; i++)
        {
            ReignRecord reign = pReigns[i];
            bool banditReign = IsBanditReignName(reign.realm);
            ChronicleVolumeSource origin = pPerson.reignSources.TryGetValue(reign, out ChronicleVolumeSource original)
                ? original : pSource;
            string pre = origin.stage != null ? "前承" + RestorationContinuity.Label(origin.stage) + "。" : string.Empty;
            int endYear = reign.reignEndYear > 0 ? reign.reignEndYear : (reign.deathYear > 0 ? reign.deathYear : -1);
            // 2026-12-22 用户：在位之王不该写「终年失载」。仍未终任（无去位年、无卒年、且是最后一任）→ 算到今年，写「至今（XX年），在位N年」。
            int curYear = 0;
            try { curYear = Date.getCurrentYear(); } catch { }
            bool stillReigning = endYear <= 0 && i == pReigns.Count - 1;
            if (stillReigning && curYear > 0 && reign.year > 0 && curYear >= reign.year) endYear = curYear;
            int duration = reign.year > 0 && endYear >= reign.year ? endYear - reign.year + 1 : -1;
            string span = (endYear > 0
                    ? (stillReigning ? "至今（" + ChronicleEvents.YearText(endYear) + "年）" : "至" + ChronicleEvents.YearText(endYear))
                    : "终年失载")
                + (duration > 0 ? (string.IsNullOrEmpty(reign.restorationRole) ? "，在位" : "，本任历")
                    + ChronicleEvents.CountText(duration) + "年" : string.Empty);
            // 2026-12-22：贼首任期写「为X贼首」（不写作国王、不套即位来路）；其余照旧。
            // 2026-12-22 用户：别国国王要标上哪国 —— 该任不在本国（origin.kingdomId != pSource.kingdomId）→「为{国名}之王，…」。
            bool foreignReign = origin != null && origin.stage == null && origin.kingdomId != pSource.kingdomId;
            string originName = foreignReign ? CountryName(origin) : string.Empty;
            string head;
            if (banditReign)
                head = pre + pName + "为" + (reign.realm ?? "贼") + "贼首；" + span;
            else if (foreignReign && originName.Length > 0)
                head = pre + pName + "为" + originName + "之王，" + ChronicleExport.AccessionPhrase(reign) + "；" + span;
            else
                head = pre + pName + ChronicleExport.AccessionPhrase(reign) + "；" + span;
            AddEntry(pOut, reign.year, PHASE_REIGN, head, "即位年失载，");

            if (!banditReign)
            {
                List<string> trends = new List<string>();
                string cities = ReignStatsText.Trend("城", "座", reign.reignCities, reign.endCities);
                string land = ReignStatsText.Trend("疆", "里", reign.reignLand, reign.endLand);
                string population = ReignStatsText.Trend("民", "口", reign.reignPopulation, reign.endPopulation);
                string troops = ReignStatsText.Trend("兵", "人", reign.reignTroops, reign.endTroops);
                if (cities.Length > 0) trends.Add(cities);
                if (land.Length > 0) trends.Add(land);
                if (population.Length > 0) trends.Add(population);
                if (troops.Length > 0) trends.Add(troops);
                if (trends.Count > 0) AddEntry(pOut, reign.year, PHASE_REIGN, string.Join("，", trends.ToArray()));

                int wars = reign.warWon + reign.warLost + reign.warPeace;
                if (wars > 0)
                {
                    string war = "凡战" + ChronicleEvents.CountText(wars);
                    if (reign.warWon > 0) war += "，胜" + ChronicleEvents.CountText(reign.warWon);
                    if (reign.warLost > 0) war += "，败" + ChronicleEvents.CountText(reign.warLost);
                    if (reign.warPeace > 0) war += "，和" + ChronicleEvents.CountText(reign.warPeace);
                    AddEntry(pOut, reign.year, PHASE_REIGN, war);
                    if (reign.deadOurs > 0 || reign.deadTheirs > 0)
                    {
                        string loss = "我折" + CasualtyText(reign.deadOurs, pCasualtyFactor)
                            + "，彼折" + CasualtyText(reign.deadTheirs, pCasualtyFactor);
                        AddEntry(pOut, reign.year, PHASE_REIGN, loss);
                    }
                }
                if (i == 0)
                {
                    string together = TogetherLine(origin, pPerson, reign);
                    // 2026-12-23：每条都冠年 → 不再写「是岁，」；同年并置语义由「同年条目」体现。
                    if (together.Length > 0) AddEntry(pOut, reign.year, PHASE_REIGN, together);
                }
            }
        }
    }


    private static string CasualtyText(int pValue, int pFactor)
    {
        if (pValue <= 0) return "失载";
        return pFactor == 1 ? ChronicleEvents.CountText(pValue) : ((long)pValue * pFactor).ToString();
    }

    /// <summary>
    /// 同时并置（宪法 10.11.6）：只并置同年同国他人已冻结之事，一条任期至多一句，
    /// 即位先于太守；不跨年、不跨国，也不由并置推因果。
    /// </summary>
    private static string TogetherLine(ChronicleVolumeSource pSource, ChronicleBiography pPerson, ReignRecord pReign)
    {
        if (pReign.year <= 0) return string.Empty;
        if (pSource.reignFacts != null)
        {
            for (int i = 0; i < pSource.reignFacts.Count; i++)
            {
                ReignFact fact = pSource.reignFacts[i];
                if (fact == null || fact.year != pReign.year || fact.actorId == pPerson.actorId) continue;
                if (fact.kingdomId >= 0 && fact.kingdomId != pSource.kingdomId) continue;
                string other = ActorName(pSource, fact.actorId);
                if (other.Length > 0) return other + "即位";
            }
        }
        if (pSource.lordships != null)
        {
            LordshipRecord first = null;
            for (int i = 0; i < pSource.lordships.Count; i++)
            {
                LordshipRecord fact = pSource.lordships[i];
                if (fact == null || fact.year != pReign.year || fact.actorId == pPerson.actorId) continue;
                if (fact.kingdomId >= 0 && fact.kingdomId != pSource.kingdomId) continue;
                if (first == null || fact.cityId < first.cityId) first = fact;
            }
            if (first != null)
            {
                string city = string.IsNullOrEmpty(first.cityName) ? "失载之城" : first.cityName;
                string other = ActorName(pSource, first.actorId);
                if (other.Length > 0) return other + "为" + city + "太守";
            }
        }
        return string.Empty;
    }

    /// <summary>2026-12-22 用户定：列传末尾写「终年多少（岁）」。死年/生年取世系档案（deathYear - birth）；缺则用国王任期的 deathAge。</summary>
    private static void AgeLine(ChronicleVolumeSource pSource, ChronicleBiography pPerson, List<ReignRecord> pReigns, List<string> pTail)
    {
        try
        {
            int dYear = -1;
            int age = -1;
            KinNode selfNode = new KinNode();
            bool hasNode = false;
            try { hasNode = pSource != null && pSource.graph != null && pSource.graph.TryGet(pPerson.actorId, out selfNode); } catch { hasNode = false; }
            if (hasNode && selfNode.deathYear > 0)
            {
                dYear = selfNode.deathYear;
                if (selfNode.birth != KinNode.UNKNOWN_BIRTH && selfNode.birth <= selfNode.deathYear)
                    age = selfNode.deathYear - selfNode.birth;
            }
            if (pReigns != null)
            {
                for (int i = 0; i < pReigns.Count; i++)
                {
                    ReignRecord rr = pReigns[i];
                    if (rr == null) continue;
                    if (dYear <= 0 && rr.deathYear > 0) dYear = rr.deathYear;
                    if (age < 0 && rr.deathAge > 0) age = rr.deathAge;
                }
            }
            if (dYear <= 0) return;   // 尚在世 / 卒年不可考 → 不写终年
            pTail.Add(age >= 0 ? "终年" + ChronicleEvents.CountText(age) + "岁。" : "终年失载。");
        }
        catch { }
    }


    /// <summary>终局（2026-12-20 改为入时间线 entries；谥号庙号入 tail）：去位或身死、死地与享年、谥号庙号；谥号只书其字，不载谥法判据。</summary>
    private static void EndingEntries(ChronicleVolumeSource pSource, ChronicleBiography pPerson, string pName,
                                      List<ReignRecord> pReigns, List<DatedLine> pOut, List<string> pTail)
    {
        // 2026-12-22：贼首（流寇王）任期不进「终局」（不写「国终/卒」；死讯仍走人物档案）
        List<ReignRecord> realReigns = new List<ReignRecord>();
        for (int ri = 0; ri < pReigns.Count; ri++)
            if (pReigns[ri] != null && !IsBanditReignName(pReigns[ri].realm)) realReigns.Add(pReigns[ri]);
        if (realReigns.Count > 0)
        {
            ReignRecord last = realReigns[realReigns.Count - 1];
            if (last.deathYear > 0 || !string.IsNullOrEmpty(last.deathNarrative))
            {
                string narrative = last.deathNarrative == null ? string.Empty : last.deathNarrative.Trim();
                if (narrative.Length == 0)
                {
                    DeathFact fact = new DeathFact
                    {
                        cause = last.deathCause == null ? string.Empty : last.deathCause,
                        foe = last.deathFoe
                    };
                    int seed = ChronicleText.StableSeed(pSource.kingdomId, pPerson.actorId, last.deathYear, "death");
                    narrative = ChronicleText.DeathSentence(string.Empty, pName, fact, last.deathCity, last.deathAge, seed);
                }
                AddEntry(pOut, last.deathYear, PHASE_END, narrative);
            }
            else if (last.reignEndYear > 0 && last.endKind != ReignEndKind.Unknown && last.endKind != ReignEndKind.Death)
            {
                if (last.endKind == ReignEndKind.CountryEnded)
                    AddEntry(pOut, last.reignEndYear, PHASE_END, pName + "国终");
                else if (last.endKind == ReignEndKind.Captured)
                {
                    // 2026-12-19：被掠失位（未死）——不写「退位/去位」，写明为谁所掠、失王位。
                    string by = DisplacementKingdom(pPerson, last.reignEndYear);
                    AddEntry(pOut, last.reignEndYear, PHASE_END,
                        pName + (by.Length > 0 ? "为" + by + "所掠" : "被掠") + "，失王位");
                }
                else
                    AddEntry(pOut, last.reignEndYear, PHASE_END,
                        ChronicleText.AbdicationSentence(pName,
                            ChronicleText.AbdicationSeed(pPerson.actorId, last.reignEndYear, "end")));
            }
            else if (last.reignEndYear > 0)
                AddEntry(pOut, last.reignEndYear, PHASE_END, pName + "卒");
            string post = ChronicleText.PosthumousEnding(last.posthumous, last.revisedPosthumous,
                last.EffectivePosthumous, last.HasPosthumousDecree);
            if (!string.IsNullOrEmpty(post)) pTail.Add(post);
            ChronicleVolumeSource origin = pPerson.reignSources.TryGetValue(last, out ChronicleVolumeSource recorded)
                ? recorded : pSource;
            string temple = RestorationContinuity.Temple(pSource.kingdomId,
                RestorationContinuity.ViewDynasty(pSource.kingdomId, origin.kingdomId, last.dynastyIndex), last);
            if (!string.IsNullOrEmpty(temple)) pTail.Add("庙号" + temple.Trim() + "。");
        }
        else
        {
            KinNode self;
            if (pSource.graph != null && pSource.graph.TryGet(pPerson.actorId, out self) && self.deathYear > 0)
            {
                string attackType, legacyCause, foe;
                bool hasCause = LineageLedger.TryReadActorDeathCause(pPerson.actorId, out attackType, out legacyCause, out foe);
                // 普通死者不入「王崩」的套语：把死因写成正文谓语；战殁/兵害/被弑仍分三体。
                string end = pName + (hasCause
                    ? ChronicleText.CommonerDeathPhrase(legacyCause, foe, attackType) : "卒");
                AddEntry(pOut, self.deathYear, PHASE_END, end);
            }
        }
    }


    /// <summary>2026-12-19：某年掠走此人的国家名（取被掠事实；无则空串）。</summary>
    private static string DisplacementKingdom(ChronicleBiography pPerson, int pYear)
    {
        if (pPerson == null || pPerson.displacements == null) return string.Empty;
        for (int i = 0; i < pPerson.displacements.Count; i++)
        {
            DisplacementRecord d = pPerson.displacements[i];
            if (d == null || d.year != pYear) continue;
            return (d.toKingdomName ?? string.Empty).Trim();
        }
        return string.Empty;
    }

    /// <summary>后事（2026-12-20）：只写有名字的子嗣。
    /// 用户定：删「其后X城太守为Y」——宗法制为终身制，太守换任（迁/罢/满任）不再写后继。</summary>
    private static void AftermathEntries(ChronicleVolumeSource pSource, ChronicleBiography pPerson, List<string> pTail)
    {
        string children = ChildrenLine(pSource, pPerson);
        if (!string.IsNullOrEmpty(children)) pTail.Add(children);
    }


    private static string ChildrenLine(ChronicleVolumeSource pSource, ChronicleBiography pPerson)
    {
        if (pSource.graph == null) return string.Empty;
        List<long> ids;
        if (!pSource.graph.TryGetChildIds(pPerson.actorId, out ids) || ids.Count == 0) return string.Empty;
        List<string> sons = new List<string>();
        List<string> daughters = new List<string>();
        for (int i = 0; i < ids.Count; i++)
        {
            KinNode child;
            if (!pSource.graph.TryGet(ids[i], out child) || string.IsNullOrEmpty(child.name)) continue;
            if (child.female) daughters.Add(child.name.Trim());
            else sons.Add(child.name.Trim());
        }
        sons.Sort(StringComparer.Ordinal);
        daughters.Sort(StringComparer.Ordinal);
        List<string> parts = new List<string>();
        if (sons.Count > 0) parts.Add("子" + NameList(sons));
        if (daughters.Count > 0) parts.Add("女" + NameList(daughters));
        return parts.Count == 0 ? string.Empty : string.Join("，", parts.ToArray()) + "。";
    }

    private static string NameList(List<string> pNames)
    {
        if (pNames.Count <= 5) return string.Join("、", pNames.ToArray());
        return string.Join("、", pNames.GetRange(0, 5).ToArray()) + "等" + ChronicleEvents.CountText(pNames.Count) + "人";
    }

    private static List<ReignRecord> SortedReigns(List<ReignRecord> pReigns)
    {
        List<ReignRecord> reigns = new List<ReignRecord>();
        HashSet<long> seen = new HashSet<long>();
        if (pReigns != null)
            for (int i = 0; i < pReigns.Count; i++)
            {
                ReignRecord record = pReigns[i];
                if (record == null) continue;
                // 同一任既可能由即位事实匹配进档，也可能在正文遍历时再进一次，按 reignId 去重。
                if (record.reignId >= 0 && !seen.Add(record.reignId)) continue;
                reigns.Add(record);
            }
        reigns.Sort((a, b) =>
        {
            int cmp = a.year.CompareTo(b.year);
            if (cmp == 0) cmp = a.seq.CompareTo(b.seq);
            return cmp != 0 ? cmp : a.reignId.CompareTo(b.reignId);
        });
        return reigns;
    }

    private static int CompareLordship(LordshipRecord a, LordshipRecord b)
    {
        int cmp = a.year.CompareTo(b.year);
        if (cmp == 0) cmp = a.cityId.CompareTo(b.cityId);
        if (cmp == 0) cmp = string.CompareOrdinal(a.cityName, b.cityName);
        return cmp;
    }

    private static void AppendSentence(StringBuilder pText, string pSentence)
    {
        if (string.IsNullOrEmpty(pSentence)) return;
        pText.Append("　　").Append(pSentence).Append('\n');
    }

    private static void AppendYearSentence(StringBuilder pText, int pYear, string pUnknownYear, string pBody)
    {
        pText.Append("　　");
        if (pYear > 0) pText.Append(ChronicleEvents.YearText(pYear)).Append('，');
        else pText.Append(pUnknownYear);
        pText.Append(pBody).Append("。\n");
    }

    private sealed class DatedLine { internal int year; internal int order; internal int phase; internal string text; }

    internal sealed class YearSpan { internal int start; internal int end; }

    private static int UnionYears(List<YearSpan> pSpans)
    {
        pSpans.Sort((a, b) => a.start != b.start ? a.start.CompareTo(b.start) : a.end.CompareTo(b.end));
        int start = pSpans[0].start, end = pSpans[0].end;
        long total = 0;
        for (int i = 1; i < pSpans.Count; i++)
        {
            if (pSpans[i].start <= end) end = Math.Max(end, pSpans[i].end);
            else { total += (long)end - start; start = pSpans[i].start; end = pSpans[i].end; }
        }
        total += (long)end - start;
        return (int)Math.Min(int.MaxValue, total);
    }

    private static ChronicleBiography Person(Dictionary<long, ChronicleBiography> pPeople, long pId, string pName)
    {
        ChronicleBiography person;
        if (!pPeople.TryGetValue(pId, out person)) pPeople[pId] = person = new ChronicleBiography { actorId = pId };
        if (string.IsNullOrEmpty(person.name) && !string.IsNullOrEmpty(pName)) person.name = pName;
        return person;
    }

    private static void AddLocalYear(Dictionary<long, List<int>> pYears, long pActor, int pYear)
    {
        if (pYear <= 0) return;
        List<int> years;
        if (!pYears.TryGetValue(pActor, out years)) pYears[pActor] = years = new List<int>();
        years.Add(pYear);
    }

    private static bool CountryDuring(Dictionary<long, List<int>> pYears, ClanChiefTerm pTerm)
    {
        List<int> years;
        if (!pYears.TryGetValue(pTerm.chiefId, out years)) return false;
        for (int i = 0; i < years.Count; i++)
            if (years[i] >= pTerm.startYear && (pTerm.endYear < 0 || years[i] <= pTerm.endYear)) return true;
        return false;
    }

    /// <summary>人物名：先取正文君主名，再取太守/宗子档案里记下的名字，取不到返回空串（由调用方写「姓名失载」）。</summary>
    private static string ActorName(ChronicleVolumeSource pSource, long pActor)
    {
        string name = NameFromReign(pSource, pActor);
        if (!string.IsNullOrEmpty(name)) return name;
        if (pSource.lordships != null)
            for (int i = 0; i < pSource.lordships.Count; i++)
                if (pSource.lordships[i] != null && pSource.lordships[i].actorId == pActor && !string.IsNullOrEmpty(pSource.lordships[i].actorName))
                    return pSource.lordships[i].actorName;
        if (pSource.chiefs != null)
            for (int i = 0; i < pSource.chiefs.Count; i++)
                if (pSource.chiefs[i] != null && pSource.chiefs[i].chiefId == pActor && !string.IsNullOrEmpty(pSource.chiefs[i].chiefName))
                    return pSource.chiefs[i].chiefName;
        return string.Empty;
    }

    private static string NameFromReign(ChronicleVolumeSource pSource, long pActor)
    {
        if (pSource.ledger != null && pSource.ledger.records != null)
            foreach (ReignRecord record in pSource.ledger.records)
                if (record != null && record.toId == pActor && !string.IsNullOrEmpty(record.toName)) return record.toName;
        return string.Empty;
    }

    private static string CountryName(ChronicleVolumeSource pSource)
    {
        return pSource == null || string.IsNullOrEmpty(pSource.name) ? "国名失载" : pSource.name;
    }

    private static string PersonName(string pName) { return string.IsNullOrEmpty(pName) ? "姓名失载" : pName; }
}
