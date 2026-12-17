using System;
using System.Collections.Generic;
using Chinese_Name.ui;
using Chinese_Name.ui.kit;
using Chinese_Name.utils;
using UnityEngine;

namespace Chinese_Name.debug
{
    /// <summary>开窗时拷贝只读事实；筛选、缩放只用副本，不逐帧读账本。</summary>
    internal sealed class WorldTimelineReport
    {
        internal int now;
        internal readonly List<TimelineCountryInput> countries = new List<TimelineCountryInput>();
        internal readonly Dictionary<long, Color> colors = new Dictionary<long, Color>();
        internal readonly Dictionary<long, Kingdom> kingdoms = new Dictionary<long, Kingdom>();

        internal static WorldTimelineReport Build()
        {
            var report = new WorldTimelineReport();
            if (!LineageLedger.WorldReady) return report;
            report.now = Date.getCurrentYear();
            IReadOnlyList<CountryRecord> records = LineageLedger.Countries();
            var wars = new Dictionary<long, WarRecord>();
            foreach (WarRecord war in LineageLedger.Wars()) if (war != null) wars[war.id] = war;
            foreach (CountryRecord record in records)
            {
                if (record == null || record.kingdomId < 0) continue;
                TimelineCountryInput country = ReadCountry(record, report.now, wars);
                if (country == null) continue;
                report.countries.Add(country);
                Kingdom visual = ResolveKingdomVisual(country.kingdomId);
                report.kingdoms[country.kingdomId] = visual;
                report.colors[country.kingdomId] = ResolveCountryColor(country.kingdomId, visual);
            }
            return report;
        }

        /// <summary>2026-12-20：流寇的天下年表行 —— 只一段（自起事年至今）、无朝号/无改朝；点开可看《实录》。</summary>
        private static TimelineCountryInput ReadBanditCountry(CountryRecord record, Kingdom pKingdom)
        {
            if (record == null || pKingdom == null || pKingdom.data == null) return null;
            int since = 0;
            try { pKingdom.data.get("ext1_bandit_since", out since, 0); } catch { }
            int seq = 1;
            try { pKingdom.data.get("ext1_bandit_seq", out seq, 1); } catch { }
            int now = Date.getCurrentYear();
            int start = since > 0 ? since : (record.firstSeenYear > 0 ? record.firstSeenYear : 1);
            string name = pKingdom.name ?? string.Empty;
            var country = new TimelineCountryInput
            {
                kingdomId = record.kingdomId,
                currentName = name,
                firstSeenYear = start,
                earliestReignYear = start,
                lastObservedYear = now,
                alive = true,
                peakCities = 0,
                peakPopulation = 0,
            };
            country.dynasties.Add(new TimelineDynastyInput
            {
                polityIndex = 1,
                openPosition = 1,
                firstObservedYear = start,
                lastObservedYear = now,
                label = name,
                founderName = string.Empty,
                startYear = start,
                startKnown = true,
                endedKnown = false,
                current = true,
                reignCount = Math.Max(1, seq),
            });
            AddMarker(country, start, TimelineMarkerKind.Uprising, "流寇起事");
            return country;
        }

        private static TimelineCountryInput ReadCountry(CountryRecord record, int now, Dictionary<long, WarRecord> wars)
        {
            var country = new TimelineCountryInput { kingdomId = record.kingdomId,
                firstSeenYear = record.firstSeenYear, alive = !CountryIndexData.IsPast(record),
                imperialSinceYear = record.imperialSinceYear, imperialLostYear = record.imperialLostYear,
                imperialEndYear = record.regime == 0 && record.imperialLostYear >= record.imperialSinceYear
                    ? record.imperialLostYear : -1,
                everImperial = record.imperialSinceYear > 0 || record.regime == 1 };
            List<PolityView> polities = LineageLedger.PolitiesOf(record.kingdomId);
            var reignsByDynasty = new Dictionary<int, List<ReignRecord>>();
            foreach (ReignRecord reign in LineageLedger.ReignRecordsOf(record.kingdomId))
            {
                if (reign == null) continue;
                if (reign.year > 0 && (country.earliestReignYear <= 0 || reign.year < country.earliestReignYear))
                    country.earliestReignYear = reign.year;
                country.lastObservedYear = Math.Max(country.lastObservedYear, Math.Max(reign.year, reign.reignEndYear));
                country.peakCities = Math.Max(country.peakCities, Math.Max(reign.reignCities, reign.peakCities));
                country.peakPopulation = Math.Max(country.peakPopulation, reign.reignPopulation);
                if (reign.statsKnown)
                {
                    country.peakCities = Math.Max(country.peakCities, reign.endCities);
                    country.peakPopulation = Math.Max(country.peakPopulation, reign.endPopulation);
                }
                country.everImperial |= reign.imperial;
                List<ReignRecord> list;
                if (!reignsByDynasty.TryGetValue(reign.dynastyIndex, out list))
                    reignsByDynasty[reign.dynastyIndex] = list = new List<ReignRecord>();
                list.Add(reign);
            }
            if (record.endStatsKnown)
            {
                country.peakCities = Math.Max(country.peakCities, record.endCities);
                country.peakPopulation = Math.Max(country.peakPopulation, record.endPopulation);
            }
            int validPolityCount = 0;
            for (int i = 0; i < polities.Count; i++)
            {
                PolityView polity = polities[i];
                // 2026-12-20：清掉流寇时代误记的「空名朝」（换一任算改朝 / 无名之国）→ 跳过
                if (string.IsNullOrEmpty(polity.name) && string.IsNullOrEmpty(polity.realm) && string.IsNullOrEmpty(polity.firstName)) continue;
                validPolityCount++;
                RestorationAccession restoration = polity.restoration;
                var dynasty = new TimelineDynastyInput { polityIndex = polity.index, openPosition = i + 1,
                    label = CountryIndexData.Name(polity), founderName = polity.founderName,
                    restored = restoration != null, restorationYear = restoration?.year ?? -1,
                    restorationSource = restoration?.sourceName ?? string.Empty,
                    restorationSuccessor = restoration?.successorName ?? string.Empty,
                    startYear = polity.foundedYear, startKnown = polity.foundedYear > 0,
                    endYear = polity.endedYear, endedKnown = polity.endedKnown,
                    endKind = polity.endKind, current = polity.current };
                List<ReignRecord> reigns;
                if (reignsByDynasty.TryGetValue(polity.index, out reigns))
                {
                    dynasty.reignCount = reigns.Count;
                    foreach (ReignRecord reign in reigns)
                    {
                        if (reign.year > 0 && (dynasty.firstObservedYear <= 0 || reign.year < dynasty.firstObservedYear))
                            dynasty.firstObservedYear = reign.year;
                        dynasty.lastObservedYear = Math.Max(dynasty.lastObservedYear, Math.Max(reign.year, reign.reignEndYear));
                    }
                }
                country.dynasties.Add(dynasty);
                country.currentName = string.IsNullOrEmpty(polity.name) ? dynasty.label : polity.name;
                if (restoration != null)
                {
                    RestorationClaim claim = record.restoration;
                    if (claim.year > 0)
                        AddMarker(country, claim.year, TimelineMarkerKind.Uprising, claim.naming?.claimantName);
                    if (restoration.year > 0)
                        AddMarker(country, restoration.year, TimelineMarkerKind.Restoration, restoration.successorName);
                }
                else if (polity.foundedYear > 0)
                    AddMarker(country, polity.foundedYear, i == 0 ? TimelineMarkerKind.Founded : TimelineMarkerKind.DynastyChanged, dynasty.label);
                if (polity.endedKnown && polity.endedYear > 0)
                {
                    country.lastObservedYear = Math.Max(country.lastObservedYear, polity.endedYear);
                    if (polity.endKind == CountryEndKind.Usurped) AddMarker(country, polity.endedYear, TimelineMarkerKind.Usurped, dynasty.label);
                    if (polity.endKind == CountryEndKind.Removed) AddMarker(country, polity.endedYear, TimelineMarkerKind.Ended, dynasty.label);
                }
            }
            if (validPolityCount > 0)
            foreach (CountryEvent item in LineageLedger.CountryEvents(record.kingdomId))
            {
                if (item == null || item.year <= 0) continue;
                country.lastObservedYear = Math.Max(country.lastObservedYear, item.year);
                TimelineMarkerKind kind;
                if (item.kind == CountryEventKind.Founded)
                {
                    if (polities.Count > 0 && polities[0].restoration != null &&
                        (item.year == polities[0].foundedYear || item.year == record.restoration.year)) continue;
                    kind = TimelineMarkerKind.Founded;
                }
                else if (item.kind == CountryEventKind.DynastyChanged)
                {
                    // 2026-12-20：流寇时代误记的「改朝」事件（无对应有效朝）→ 只在有多个有效朝时才画改朝
                    if (validPolityCount <= 1) continue;
                    kind = TimelineMarkerKind.DynastyChanged;
                }
                else if (item.kind == CountryEventKind.Usurped) kind = TimelineMarkerKind.Usurped;
                else if (item.kind == CountryEventKind.CoupWithinDynasty) kind = TimelineMarkerKind.PalaceCoup;
                else if (item.kind == CountryEventKind.Ended) kind = TimelineMarkerKind.Ended;
                else continue;
                AddMarker(country, item.year, kind, item.note);
            }
            int terminal = -1;
            foreach (TimelineDynastyInput dynasty in country.dynasties)
                if (dynasty.current && dynasty.endedKnown) terminal = dynasty.endYear;
            // 亡国后年度补摘帝号可能晚一拍；标记和金边均不越过可证国家终年。
            if (country.imperialSinceYear > 0 && (terminal <= 0 || country.imperialSinceYear <= terminal))
                AddMarker(country, country.imperialSinceYear, TimelineMarkerKind.Imperial, string.Empty);
            if (country.imperialLostYear >= country.imperialSinceYear && country.imperialLostYear > 0
                && (terminal <= 0 || country.imperialLostYear <= terminal))
                AddMarker(country, country.imperialLostYear, TimelineMarkerKind.LostMandate,
                    L("cn_world_timeline_lost_note", "最近一次失鼎或去帝号记录；恢复年份未载。"));
            // 历史 normal 战争没有持久正统战标识，只消费仍在的显式关联。
            WarRecord currentWar;
            if (record.imperialWarId >= 0 && wars.TryGetValue(record.imperialWarId, out currentWar))
            {
                WarParticipantRecord participant = currentWar.ParticipantOf(record.kingdomId);
                bool belongs = participant != null || currentWar.attackerKingdomId == record.kingdomId
                    || currentWar.defenderKingdomId == record.kingdomId || currentWar.attackerIds.Contains(record.kingdomId)
                    || currentWar.defenderIds.Contains(record.kingdomId);
                int joined = participant != null ? participant.joinedYear : currentWar.startUnknown ? -1 : currentWar.startYear;
                if (belongs && joined > 0) AddMarker(country, joined, TimelineMarkerKind.ImperialWar, currentWar.name);
            }
            // 2026-12-20：无名之国兜底 —— polity 空名时取 nameHistory 里最后一个非空名
            if (string.IsNullOrEmpty(country.currentName) && record.nameHistory != null)
            {
                for (int i = record.nameHistory.Count - 1; i >= 0; i--)
                {
                    string nm = record.nameHistory[i];
                    if (!string.IsNullOrEmpty(nm)) { country.currentName = nm; break; }
                }
            }
            if (string.IsNullOrEmpty(country.currentName)) country.currentName = L("cn_country_unnamed", "无名之国");
            return country;
        }

        private static void AddMarker(TimelineCountryInput country, int year, TimelineMarkerKind kind, string detail)
        {
            TimelineMarkerInput found = country.markers.Find(x => x.year == year && x.kind == kind);
            if (found != null)
            {
                if (!string.IsNullOrEmpty(detail) && found.detail != detail)
                    found.detail = string.IsNullOrEmpty(found.detail) ? detail : found.detail + "\n" + detail;
                return;
            }
            country.markers.Add(new TimelineMarkerInput { year = year, kind = kind,
                label = MarkerName(kind), detail = detail ?? string.Empty });
        }

        internal static string MarkerName(TimelineMarkerKind kind)
        {
            string[] names = { "立国", "改朝", "篡立", "称帝", "失鼎／去帝号", "正统之战", "亡国", "起兵", RestorationAccession.Label, "宗室夺位" };
            return L("cn_world_timeline_mark_" + (int)kind, names[(int)kind]);
        }

        internal static Kingdom ResolveKingdomVisual(long kingdomId)
        {
            Kingdom live = World.world == null || World.world.kingdoms == null ? null : World.world.kingdoms.get(kingdomId);
            return live ?? CountryIndexData.DeadKingdom(kingdomId);
        }

        internal static Color ResolveCountryColor(long kingdomId)
        {
            return ResolveCountryColor(kingdomId, ResolveKingdomVisual(kingdomId));
        }

        internal static Color ResolveCountryColor(long kingdomId, Kingdom source)
        {
            ColorAsset asset = source == null ? null : source.getColor();
            if (asset != null) return asset.getColorMain();
            Color[] palette = { UiPalette.IdentityActing, UiPalette.Adopted, UiPalette.ReaderGold,
                UiPalette.LineageFemale, UiPalette.LineageMale, UiPalette.ReaderMuted };
            uint hash = unchecked((uint)kingdomId ^ (uint)(kingdomId >> 32));
            return Color.Lerp(UiPalette.TableRow, palette[hash % (uint)palette.Length], 0.65f);
        }

        private static string L(string key, string fallback) { return UiKit.Localize(key, fallback); }
    }
}
