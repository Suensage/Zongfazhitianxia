using System;
using System.Collections.Generic;

namespace ZongFaZhiExt.Core
{
    /// <summary>
    /// 姓氏统计聚合（需求2）。
    ///
    /// 数据来源与键名均来自宗法制本体已确认的常量：
    ///   DataS.family_name   = "chinese_family_name"
    ///   DataS.clan_surname  = "chinese_clan_surname"
    ///
    /// 读取方式照抄本体 KinUtils.GetSurname：
    ///   actor.data.get(KEY, out string value, string.Empty)
    /// 这是 data.get 的三参数重载；不能用 Handle 版本的两参数写法。
    /// </summary>
    internal static class SurnameStats
    {
        public const string KeyFamilyName = "chinese_family_name";
        public const string KeyClanSurname = "chinese_clan_surname";

        /// <summary>一个姓氏的统计结果。</summary>
        public sealed class Entry
        {
            public string surname;
            /// <summary>当前在世人口。</summary>
            public int living;
            public int male;
            public int female;
            /// <summary>该姓氏的王国数。</summary>
            public int kingdoms;
            /// <summary>王国名列表（最多保留 8 个）。</summary>
            public List<string> kingdomNames = new List<string>();
            /// <summary>该姓氏的氏族数。</summary>
            public int clans;
        }

        /// <summary>扫描全图按姓氏聚合，返回按在世人口降序的列表。</summary>
        public static List<Entry> Collect(out string pError)
        {
            pError = null;
            var map = new Dictionary<string, Entry>(StringComparer.Ordinal);

            try
            {
                if (World.world == null || World.world.units == null)
                {
                    pError = "世界未加载";
                    return new List<Entry>();
                }

                List<Actor> units = World.world.units.units_only_alive;
                if (units == null)
                {
                    pError = "单位列表不可用";
                    return new List<Entry>();
                }

                for (int i = 0; i < units.Count; i++)
                {
                    Actor actor = units[i];
                    if (actor == null || actor.data == null) continue;
                    if (actor.asset != null && actor.asset.is_boat) continue;

                    string surname = ReadSurname(actor);
                    if (string.IsNullOrEmpty(surname)) continue;

                    Entry e = GetOrAdd(map, surname);
                    e.living++;
                    try
                    {
                        if (actor.isSexMale()) e.male++;
                        else e.female++;
                    }
                    catch
                    {
                    }
                }

                // 王国归属
                try
                {
                    if (World.world.kingdoms != null)
                    {
                        foreach (Kingdom k in World.world.kingdoms.list)
                        {
                            if (k == null) continue;
                            string ks = null;
                            try
                            {
                                Actor king = k.king;
                                if (king != null) ks = ReadSurname(king);
                            }
                            catch
                            {
                            }
                            if (string.IsNullOrEmpty(ks)) continue;

                            Entry e = GetOrAdd(map, ks);
                            e.kingdoms++;
                            if (e.kingdomNames.Count < 8)
                            {
                                string nm = SafeName(k);
                                if (!string.IsNullOrEmpty(nm)) e.kingdomNames.Add(nm);
                            }
                        }
                    }
                }
                catch
                {
                }

                // 氏族计数
                try
                {
                    if (World.world.clans != null)
                    {
                        foreach (Clan c in World.world.clans.list)
                        {
                            if (c == null || c.data == null) continue;
                            string cs = null;
                            try { c.data.get(KeyClanSurname, out cs, string.Empty); } catch { }
                            if (string.IsNullOrEmpty(cs)) continue;
                            GetOrAdd(map, cs).clans++;
                        }
                    }
                }
                catch
                {
                }

                var list = new List<Entry>(map.Values);
                list.Sort((a, b) =>
                {
                    int r = b.living.CompareTo(a.living);
                    return r != 0 ? r : string.CompareOrdinal(a.surname, b.surname);
                });
                return list;
            }
            catch (Exception ex)
            {
                pError = ex.Message;
                return new List<Entry>();
            }
        }

        private static Entry GetOrAdd(Dictionary<string, Entry> pMap, string pSurname)
        {
            if (!pMap.TryGetValue(pSurname, out Entry e))
            {
                e = new Entry { surname = pSurname };
                pMap[pSurname] = e;
            }
            return e;
        }

        private static string ReadSurname(Actor pActor)
        {
            if (pActor == null || pActor.data == null) return null;
            try
            {
                pActor.data.get(KeyFamilyName, out string v, string.Empty);
                return string.IsNullOrEmpty(v) ? null : v;
            }
            catch
            {
                return null;
            }
        }

        private static string SafeName(Kingdom pKingdom)
        {
            try { return pKingdom.name ?? string.Empty; } catch { return string.Empty; }
        }
    }
}
