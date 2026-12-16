using System;
using System.Collections.Generic;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.States
{
    /// <summary>
    /// 需求23 追加（2026-12-15）：国号唯一性（扩展侧兜底 + 扩展改名点去重）。
    ///
    /// 背景：世界生成时出现过**两个「金朝」**（游牧金朝 + 农耕金朝）→ 日志里 `[金朝 ⇄ 金朝] 劫掠/宣战`，
    /// 盟友被卷进「盟友打盟友」。本体 `RealmNamer` 已加建国/改朝的唯一性；这里再做两件事：
    ///   ① 扩展自己的改名点（商业/游牧/殖民地/恢复国号）改名后调 MakeUnique；
    ///   ② 年度巡检 EnsureAllUnique：任何途径（本体改朝/称帝/篡位/复国/旧档）留下的重名，
    ///      保留最早建国者，其余加「东南西北前后」前缀。
    ///
    /// 前缀规则（用户定：东/南/西/北/前/后）：
    ///   · 原名已有方位/前后前缀（「北宋」）→ 只替换首字（「东宋」），不叠加（杜绝「北北宋」「南北宋」）；
    ///   · 逐个前缀试，取第一个未被存活国家占用的；全占 → 兜底加数字。
    /// </summary>
    internal static class NameUniqueness
    {
        private static readonly string[] Prefixes = { "东", "南", "西", "北", "前", "后" };

        /// <summary>给 pName 生成一个不与其它存活国家重复的名字；不重复则原样返回。</summary>
        public static string MakeUnique(Kingdom pSelf, string pName)
        {
            if (string.IsNullOrWhiteSpace(pName)) return pName;

            string name = pName.Trim();
            try
            {
                if (pSelf != null && pSelf.data != null)
                {
                    string own = "";
                    try { own = pSelf.name ?? ""; } catch { }
                    if (!string.IsNullOrEmpty(own) && own.Trim() == name) return name;   // 本来就叫这个 → 不动
                }
            }
            catch { }

            var used = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                List<Kingdom> ks = World.world.kingdoms.list;
                if (ks != null)
                {
                    for (int i = 0; i < ks.Count; i++)
                    {
                        Kingdom k = ks[i];
                        if (k == null || ReferenceEquals(k, pSelf) || k.data == null) continue;
                        try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }
                        string n = "";
                        try { n = k.data.name ?? ""; } catch { }
                        if (!string.IsNullOrWhiteSpace(n)) used.Add(n.Trim());
                    }
                }
            }
            catch { }

            if (!used.Contains(name)) return name;

            // 已有前缀 → 只替换首字，避免「北北宋」
            string stem = name;
            if (name.Length >= 2 && Array.IndexOf(Prefixes, name.Substring(0, 1)) >= 0)
                stem = name.Substring(1);

            for (int i = 0; i < Prefixes.Length; i++)
            {
                string cand = Prefixes[i] + stem;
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

        /// <summary>年度巡检：所有存活国家里重名的，保留最早建国的那个（按 created_time / 列表顺序），其余改前缀。</summary>
        public static int EnsureAllUnique()
        {
            int fixedCount = 0;
            try
            {
                if (World.world == null || World.world.kingdoms == null) return 0;
                List<Kingdom> list = World.world.kingdoms.list;
                if (list == null) return 0;

                var alive = new List<Kingdom>();
                for (int i = 0; i < list.Count; i++)
                {
                    Kingdom k = list[i];
                    if (k == null || k.data == null) continue;
                    try { if (k.isRekt() || !k.isAlive()) continue; } catch { continue; }
                    alive.Add(k);
                }

                // 早建国的先保留（created_time 小者优先；相等按列表顺序）
                alive.Sort(delegate (Kingdom a, Kingdom b)
                {
                    double ta = 0, tb = 0;
                    try { ta = a.data.created_time; } catch { }
                    try { tb = b.data.created_time; } catch { }
                    if (ta <= 0 && tb <= 0) return 0;
                    if (ta <= 0) return 1;
                    if (tb <= 0) return -1;
                    return ta.CompareTo(tb);
                });

                var used = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < alive.Count; i++)
                {
                    Kingdom k = alive[i];
                    string nm = "";
                    try { nm = k.name ?? ""; } catch { }
                    nm = nm.Trim();
                    if (nm.Length == 0) continue;

                    if (used.Add(nm)) continue;

                    // 重名 → 前缀
                    string nn = MakeUnique(k, nm);
                    if (nn == nm) { used.Add(nm); continue; }

                    try { k.setName(nn, true); } catch { }
                    used.Add(nn);
                    fixedCount++;
                    ExtLog.Info($"NameUniq: [{nm}] 国号重名（保留早建国者）→ [{nn}]");
                    try { ZongFaZhiExt.Chronicle.Ext1Chronicle.NameDisambiguated(k, nm, nn); } catch { }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("NameUniqueness.EnsureAllUnique: " + e.Message);
            }
            return fixedCount;
        }
    }
}
