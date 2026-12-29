using System;
using System.Collections.Generic;

namespace Chinese_Name.debug;

/// <summary>
/// 同年事件的显示次序。账本按发生时的写入序保存，不回头改事实；但不同系统
/// 报同一年的条目时，偶尔会把结果写在起因前。这里只纠正有明确因果的两类倒序，
/// 其余同年条目原样不动（尤其不把身死一律挪到最后：王既死而国继亡，国亡应在后）。
/// </summary>
internal static class ChronicleOrdering
{
    private static bool IsElection(string pText)
    {
        return !string.IsNullOrEmpty(pText)
            && pText.IndexOf("王位虚，众推", StringComparison.Ordinal) >= 0;
    }

    private static bool IsAccession(string pText)
    {
        if (string.IsNullOrEmpty(pText)) return false;
        return pText.IndexOf("即位，改元", StringComparison.Ordinal) >= 0
            || pText.IndexOf("开国，改元", StringComparison.Ordinal) >= 0
            || pText.IndexOf("改朝，国号", StringComparison.Ordinal) >= 0;
    }

    private static bool IsWarDeclaration(string pText)
    {
        if (string.IsNullOrEmpty(pText)) return false;
        // 宣战/应战的几种史笔：王兴兵伐X、王帅师伐X、某入寇王发兵拒之、某来伐王御之。
        return pText.IndexOf("兴兵伐", StringComparison.Ordinal) >= 0
            || pText.IndexOf("帅师伐", StringComparison.Ordinal) >= 0
            || pText.IndexOf("入寇", StringComparison.Ordinal) >= 0
            || pText.IndexOf("来伐", StringComparison.Ordinal) >= 0;
    }

    private static bool IsWarDefection(string pText)
    {
        return !string.IsNullOrEmpty(pText)
            && pText.IndexOf("军费不继", StringComparison.Ordinal) >= 0;
    }

    /// <summary>
    /// 稳定修复同年倒序；不跨年，不改变其它同年条目的相对次序。
    ///   1）选举拥立必在即位之前（即使两条之间夹着公族、营建等同年条目）；
    ///   2）同年有宣战/应战报道时，军费不继的逃兵后果放到最后一条开战报道之后。
    /// 国亡/绝嗣、身死与身后事保持原写入先后，不用一条通用「死亡最后」规则硬排。
    /// </summary>
    public static void RepairSameYear<T>(IList<T> pItems, Func<T, int> pYear, Func<T, string> pText) where T : class
    {
        if (pItems == null || pYear == null || pText == null) return;
        int start = 0;
        while (start < pItems.Count)
        {
            int end = start + 1;
            while (end < pItems.Count && pYear(pItems[end]) == pYear(pItems[start])) end++;
            if (end - start > 1) RepairGroup(pItems, start, end, pText);
            start = end;
        }
    }

    private static void RepairGroup<T>(IList<T> pItems, int pStart, int pEnd, Func<T, string> pText) where T : class
    {
        // 同年的拥立与即位：把拥立/即位两类稳定地放到本年最前（拥立先于即位）。
        bool hasElection = false, hasAccession = false;
        for (int i = pStart; i < pEnd; i++)
        {
            string text = pText(pItems[i]) ?? string.Empty;
            if (IsElection(text)) hasElection = true;
            if (IsAccession(text)) hasAccession = true;
        }
        if (hasElection || hasAccession)
        {
            List<T> front = new List<T>();
            for (int i = pStart; i < pEnd; i++)
                if (IsElection(pText(pItems[i]) ?? string.Empty)) front.Add(pItems[i]);
            for (int i = pStart; i < pEnd; i++)
                if (IsAccession(pText(pItems[i]) ?? string.Empty)) front.Add(pItems[i]);
            for (int i = pStart; i < pEnd; i++)
            {
                T item = pItems[i];
                if (IsElection(pText(item) ?? string.Empty) || IsAccession(pText(item) ?? string.Empty)) continue;
                front.Add(item);
            }
            for (int i = 0; i < front.Count; i++) pItems[pStart + i] = front[i];
        }

        // 宣战/应战在前、军费不继的逃兵在后：只移动逃兵条，其他条目相对顺序不动。
        int war = -1;
        for (int i = pStart; i < pEnd; i++)
            if (IsWarDeclaration(pText(pItems[i]) ?? string.Empty)) war = i;
        if (war < 0) return;
        List<T> defects = new List<T>();
        for (int i = pStart; i < pEnd;)
        {
            if (!IsWarDefection(pText(pItems[i]) ?? string.Empty)) { i++; continue; }
            defects.Add(pItems[i]);
            pItems.RemoveAt(i);
            pEnd--;
        }
        war = -1;
        for (int k = pStart; k < pEnd; k++)
            if (IsWarDeclaration(pText(pItems[k]) ?? string.Empty)) war = k;
        int insertAt = war + 1;
        for (int k = 0; k < defects.Count; k++) pItems.Insert(insertAt + k, defects[k]);
    }
}
