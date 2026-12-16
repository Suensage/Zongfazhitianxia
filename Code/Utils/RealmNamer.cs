using System;
using System.Collections.Generic;
using Chinese_Name.constants;
using Chinese_Name.debug;
using Chinese_Name.lineage;
using Chinese_Name.utils;

namespace Chinese_Name.utils;

/// <summary>
/// 国号生成的唯一入口。原版在 newCivKingdom 时起一次国号（KingdomNamePatch 接管）；
/// 领主篡立与非宗室主动夺位复用 GenerateName，按各自即位事务提交新名（10.8.8）。
/// 模板与参数取值与建国完全同源。
/// </summary>
internal static class RealmNamer
{
    /// <summary>
    /// 按王国原始种族的有效方案重新生成国号；资源缺失时保持原名。
    /// 建国时原版已先给过一个随机名，那次覆盖不是历史改名，只记首次观测。
    /// </summary>
    public static void RenameKingdom(Kingdom pKingdom, bool pFounding = false, Actor pFounder = null)
    {
        if (pKingdom == null || pKingdom.data == null) return;

        string restoredName;
        if (pFounding && RestorationSystem.TryFoundingName(pKingdom, pFounder, out restoredName))
        {
            restoredName = EnsureUniqueName(pKingdom, restoredName);
            pKingdom.data.name = restoredName;
            LineageLedger.ObserveCountry(pKingdom.getID(), restoredName);
            return;
        }

        string name = GenerateName(pKingdom);
        if (string.IsNullOrWhiteSpace(name)) return;

        // 2026-12-15：国号唯一性 —— 与现存国家重名时加「东南西北前后」前缀（已有前缀则替换，不叠加，
        // 不会出现「北北宋」这类名字）。「金朝」重名曾导致两个金朝互相劫掠/宣战、盟友连锁开战。
        name = EnsureUniqueName(pKingdom, name);

        string old_name = pKingdom.data.name ?? string.Empty;
        pKingdom.data.name = name;

        if (pFounding)
        {
            LineageLedger.ObserveCountry(pKingdom.getID(), name);
            return;
        }

        LineageLedger.RecordCountryRenamed(pKingdom.getID(), old_name, name,
            Date.getCurrentYear(), "改朝换号");
        SyncKingdomArmies(pKingdom);
    }

    /// <summary>
    /// 改国号开新朝时软重置原版王国历史口径（方案 B）：保留原 Kingdom 实体与外交/战争状态，
    /// 将建国时间、曾用名、历代君主与国王总数从新朝起算，并同步刷新本国在役军团名称。
    /// </summary>
    internal static void ResetVanillaHistoryForNewDynasty(Kingdom pKingdom)
    {
        if (pKingdom == null || pKingdom.data == null || pKingdom.isRekt()) return;

        if (World.world != null)
            pKingdom.data.created_time = World.world.getCurWorldTime();

        pKingdom.data.past_names?.Clear();

        if (pKingdom.hasKing() && pKingdom.king != null && pKingdom.king.data != null)
        {
            long kingId = pKingdom.king.data.id;
            LeaderEntry currentEntry = null;
            List<LeaderEntry> past = pKingdom.data.past_rulers;
            if (past != null)
            {
                for (int i = past.Count - 1; i >= 0; i--)
                {
                    if (past[i] != null && past[i].id == kingId)
                    {
                        currentEntry = past[i];
                        break;
                    }
                }
                past.Clear();
                if (currentEntry != null) past.Add(currentEntry);
            }
            if (currentEntry == null) pKingdom.addRuler(pKingdom.king);
            pKingdom.data.total_kings = 1;
        }
        else
        {
            pKingdom.data.past_rulers?.Clear();
            pKingdom.data.total_kings = 0;
        }

        SyncKingdomArmies(pKingdom);
    }

    /// <summary>王国改名后同步刷新本国在役非自定义军团的国名前缀（保留原番号）。</summary>
    internal static void SyncKingdomArmies(Kingdom pKingdom)
    {
        if (pKingdom == null || pKingdom.data == null || pKingdom.isRekt()) return;
        if (World.world?.armies == null) return;

        foreach (Army army in World.world.armies)
        {
            if (army == null || army.data == null || army.isRekt() || !army.isAlive()) continue;
            Kingdom owner = army.getCity()?.kingdom ?? army.getKingdom();
            if (owner != pKingdom || army.data.custom_name) continue;
            army.onKingdomNameChange();
        }
    }

    /// <summary>
    /// 年度巡检旧档遗留的过时军团国名前缀：仅针对已保存三段番号（army_designation）
    /// 且非玩家手改名的在役军团，补齐为当前所属国名，不改动冻结史名。
    /// </summary>
    internal static void SyncStaleArmyPrefixes()
    {
        if (World.world?.armies == null) return;

        foreach (Army army in World.world.armies)
        {
            if (army == null || army.data == null || army.isRekt() || !army.isAlive()) continue;
            if (army.data.custom_name) continue;
            army.data.get(DataS.army_designation, out string designation);
            if (string.IsNullOrWhiteSpace(designation)) continue;

            Kingdom owner = army.getCity()?.kingdom ?? army.getKingdom();
            string country = owner?.data?.name;
            if (string.IsNullOrWhiteSpace(country)) continue;

            string current = army.name ?? string.Empty;
            if (!current.StartsWith(country + "-", StringComparison.Ordinal))
                army.onKingdomNameChange();
        }
    }

    /// <summary>国号去重用的前缀（2026-12-15 用户定：东/南/西/北/前/后）。</summary>
    private static readonly string[] NamePrefixes = { "东", "南", "西", "北", "前", "后" };

    /// <summary>
    /// 国号唯一性：若 pName 已被其它存活国家占用，则用「东南西北前后」前缀区分。
    /// 规则：
    ///   · 原名已有方位/前后前缀（如「北宋」）→ 只替换首字（「东宋」「西宋」…），绝不叠成「北北宋」或「南北宋」；
    ///   · 逐个前缀试，取第一个未被占用的；全被占 → 兜底加数字（「金朝2」）；
    ///   · 不与自己的旧名比（改名时旧名就是自己）。
    /// </summary>
    internal static string EnsureUniqueName(Kingdom pKingdom, string pName)
    {
        if (string.IsNullOrWhiteSpace(pName)) return pName;

        string name = pName.Trim();
        var used = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (World.world != null && World.world.kingdoms != null && World.world.kingdoms.list != null)
            {
                foreach (Kingdom k in World.world.kingdoms.list)
                {
                    if (k == null || ReferenceEquals(k, pKingdom) || k.data == null) continue;
                    try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }
                    string n = k.data.name;
                    if (!string.IsNullOrWhiteSpace(n)) used.Add(n.Trim());
                }
            }
        }
        catch { }

        if (!used.Contains(name)) return name;

        string stem = name;
        if (name.Length >= 2 && Array.IndexOf(NamePrefixes, name.Substring(0, 1)) >= 0)
            stem = name.Substring(1);   // 已有前缀 → 替换，不叠加

        foreach (string pre in NamePrefixes)
        {
            string cand = pre + stem;
            if (cand == name) continue;
            if (!used.Contains(cand)) return cand;
        }

        for (int i = 2; i < 100; i++)
        {
            string cand = name + i;
            if (!used.Contains(cand)) return cand;
        }
        return name;
    }

    internal static string GenerateName(Kingdom kingdom, Predicate<string> accept = null)
    {
        string race = kingdom.data.original_actor_asset;
        var generator = NameStyleRuntime.GetGenerator(race, "kingdom", ResolveTemplateId(kingdom), out var context);
        if (generator == null && context == null) generator = CN_NameGeneratorLibrary.Instance.get("human_kingdom");
        if (generator == null) return null;

        var parameters = new Dictionary<string, string>();
        ParameterGetters.GetKingdomParameterGetter(generator.parameter_getter)(kingdom, parameters);
        int attempts = accept == null ? 1 : 12;
        for (int i = 0; i < attempts; i++)
        {
            string name = NameStyleRuntime.Generate(generator, parameters, context);
            if (!string.IsNullOrWhiteSpace(name) && (accept == null || accept(name))) return name;
        }
        return null;
    }

    private static string ResolveTemplateId(Kingdom pKingdom)
    {
        string race = pKingdom.data.original_actor_asset;
        return string.IsNullOrEmpty(race) ? "human_kingdom" : race + "_kingdom";
    }
}
