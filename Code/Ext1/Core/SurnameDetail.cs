using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using ZongFaZhiExt;

namespace ZongFaZhiExt.Core
{
    /// <summary>
    /// 姓氏详情：历史名人、国王数、太守数（需求② 扩展）。
    ///
    /// 数据来源（全部通过反射读宗法制的账本，不改本体）：
    ///
    ///   国王：LineageLedger.CopyReignFacts()      → List&lt;ReignFact&gt;{ actorId, kingdomId, year, clanId }
    ///         LineageLedger.CopyImperialReigns()  → 当过皇帝的记录
    ///         LineageLedger.CollectReignTitles(actorId, list) → 该人历任称号
    ///
    ///   太守：LineageLedger.CopyLordships()       → List&lt;LordshipRecord&gt;{ actorId, actorName, cityName, year, clanId }
    ///   都尉：LineageLedger.CopyGeneralships()    → List&lt;GeneralshipRecord&gt;{ actorId, actorName, armyName, startYear, endYear, clanId }（2026-12-19 加）
    ///
    ///   在世：Actor.isAlive()，按 actorId 去 World.units 查
    ///   姓氏：账本记录里的 clanId → Clan 的 clan_surname；或直接查人物 data
    ///
    /// ⚠ 宗法制这些类型都是 internal，字段名靠反射读取，找不到该字段就用默认值。
    /// </summary>
    internal static class SurnameDetail
    {
        /// <summary>一个历史人物的概况。</summary>
        public sealed class Notable
        {
            public long actorId;
            public string name;
            /// <summary>是否在世。</summary>
            public bool alive;
            /// <summary>是否当过国王/皇帝。</summary>
            public bool wasRuler;
            /// <summary>是否当过帝王（皇帝）。</summary>
            public bool wasEmperor;
            /// <summary>当过几任国王。</summary>
            public int reignCount;
            /// <summary>当过几次太守。</summary>
            public int lordshipCount;
            /// <summary>当过几任都尉（2026-12-19）。</summary>
            public int generalshipCount;
            /// <summary>都尉任过的军（军名，最多 5 条）。</summary>
            public List<string> armies = new List<string>();
            /// <summary>最早出现的年份（用于排序）。</summary>
            public int firstYear = int.MaxValue;
            /// <summary>历任称号（如「凡庄襄王」、城名等），最多保留几条。</summary>
            public List<string> titles = new List<string>();
            /// <summary>任过的城（太守）。</summary>
            public List<string> cities = new List<string>();
        }

        /// <summary>一个姓氏的汇总详情。</summary>
        public sealed class Result
        {
            public string surname;
            public int living;

            public int rulerCount;        // 出过的国王（人次）
            public int emperorCount;      // 出过的皇帝（人次）
            public int lordshipCount;     // 出过的太守（人次）
            public int generalshipCount;  // 出过的都尉（任次，2026-12-19）

            public int rulerPersons;      // 当过国王的人数
            public int emperorPersons;    // 当过皇帝的人数
            public int lordshipPersons;   // 当过太守的人数
            public int generalshipPersons;// 当过都尉的人数（2026-12-19）

            public List<Notable> notables = new List<Notable>();
        }

        // ---------------- 反射缓存 ----------------

        private static Type _reignFactType;
        private static Type _lordshipType;
        private static MethodInfo _copyReignFacts;
        private static MethodInfo _copyImperialReigns;
        private static MethodInfo _copyLordships;
        private static MethodInfo _copyGeneralships;
        private static bool _resolved;

        private static void EnsureResolved()
        {
            if (_resolved) return;
            _resolved = true;

            try
            {
                Type ledger = ZfzBridge.FindType("Chinese_Name.debug.LineageLedger");
                if (ledger == null) return;

                const BindingFlags sf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                foreach (MethodInfo m in ledger.GetMethods(sf))
                {
                    switch (m.Name)
                    {
                        case "CopyReignFacts": if (_copyReignFacts == null) _copyReignFacts = m; break;
                        case "CopyImperialReigns": if (_copyImperialReigns == null) _copyImperialReigns = m; break;
                        case "CopyLordships": if (_copyLordships == null) _copyLordships = m; break;
                        case "CopyGeneralships": if (_copyGeneralships == null) _copyGeneralships = m; break;
                    }
                }

                if (_copyReignFacts != null) _reignFactType = _copyReignFacts.ReturnType.GetGenericArguments()[0];
                if (_copyLordships != null) _lordshipType = _copyLordships.ReturnType.GetGenericArguments()[0];

                ExtLog.Info($"SurnameDetail: 账本接口 " +
                            $"(国王={_copyReignFacts != null}, 帝王={_copyImperialReigns != null}, " +
                            $"太守={_copyLordships != null}, 都尉={_copyGeneralships != null})");
            }
            catch (Exception e)
            {
                ExtLog.Warn("SurnameDetail: 解析账本接口失败 " + e.Message);
            }
        }

        // ---------------- 主入口 ----------------

        /// <summary>统计指定姓氏的历史详情。</summary>
        public static Result Collect(string pSurname)
        {
            EnsureResolved();

            var result = new Result { surname = pSurname };
            if (string.IsNullOrEmpty(pSurname)) return result;

            var map = new Dictionary<long, Notable>();
            var surnameCache = new Dictionary<long, string>();

            try
            {
                // ---- 1. 国王 ----
                if (_copyReignFacts != null)
                {
                    foreach (object fact in InvokeList(_copyReignFacts))
                    {
                        long actorId = ReadLong(fact, "actorId");
                        if (actorId < 0) continue;

                        string surname = ResolveSurnameOfActor(actorId, ReadLong(fact, "clanId"), surnameCache);
                        if (surname != pSurname) continue;

                        Notable n = GetOrAdd(map, actorId);
                        n.wasRuler = true;
                        n.reignCount++;
                        result.rulerCount++;

                        int year = (int)ReadLong(fact, "year");
                        if (year >= 0 && year < n.firstYear) n.firstYear = year;
                    }
                }

                // ---- 2. 皇帝 ----
                if (_copyImperialReigns != null)
                {
                    foreach (object fact in InvokeList(_copyImperialReigns))
                    {
                        long actorId = ReadLong(fact, "actorId");
                        if (actorId < 0) continue;

                        string surname = ResolveSurnameOfActor(actorId, ReadLong(fact, "clanId"), surnameCache);
                        if (surname != pSurname) continue;

                        Notable n = GetOrAdd(map, actorId);
                        if (!n.wasEmperor)
                        {
                            n.wasEmperor = true;
                            result.emperorCount++;
                        }
                    }
                }

                // ---- 3. 太守 ----
                if (_copyLordships != null)
                {
                    foreach (object rec in InvokeList(_copyLordships))
                    {
                        long actorId = ReadLong(rec, "actorId");
                        if (actorId < 0) continue;

                        string surname = ResolveSurnameOfActor(actorId, ReadLong(rec, "clanId"), surnameCache);
                        if (surname != pSurname) continue;

                        Notable n = GetOrAdd(map, actorId);
                        n.lordshipCount++;
                        result.lordshipCount++;

                        // 太守记录自带姓名：已故人物谱系里查不到时，这是最可靠的一手来源
                        if (string.IsNullOrEmpty(n.name))
                        {
                            string an = ReadString(rec, "actorName");
                            if (!string.IsNullOrEmpty(an)) n.name = an;
                        }

                        string city = ReadString(rec, "cityName");
                        if (!string.IsNullOrEmpty(city) && !n.cities.Contains(city) && n.cities.Count < 5)
                            n.cities.Add(city);

                        int year = (int)ReadLong(rec, "year");
                        if (year >= 0 && year < n.firstYear) n.firstYear = year;
                    }
                }

                // ---- 3b. 都尉（2026-12-19：姓氏列表名人加入都尉）----
                if (_copyGeneralships != null)
                {
                    foreach (object rec in InvokeList(_copyGeneralships))
                    {
                        long actorId = ReadLong(rec, "actorId");
                        if (actorId < 0) continue;

                        string surname = ResolveSurnameOfActor(actorId, ReadLong(rec, "clanId"), surnameCache);
                        if (surname != pSurname) continue;

                        Notable n = GetOrAdd(map, actorId);
                        n.generalshipCount++;
                        result.generalshipCount++;

                        if (string.IsNullOrEmpty(n.name))
                        {
                            string an = ReadString(rec, "actorName");
                            if (!string.IsNullOrEmpty(an)) n.name = an;
                        }

                        string army = ReadString(rec, "armyName");
                        if (!string.IsNullOrEmpty(army) && !n.armies.Contains(army) && n.armies.Count < 5)
                            n.armies.Add(army);

                        int sy = (int)ReadLong(rec, "startYear");
                        if (sy >= 0 && sy < n.firstYear) n.firstYear = sy;
                    }
                }

                // ---- 4. 补名字 + 在世状态 ----
                FillLiveInfo(map);
                FillReignTitles(map);

                result.lordshipPersons = 0;
                result.rulerPersons = 0;
                result.emperorPersons = 0;
                result.generalshipPersons = 0;

                foreach (Notable n in map.Values)
                {
                    if (n.lordshipCount > 0) result.lordshipPersons++;
                    if (n.reignCount > 0) result.rulerPersons++;
                    if (n.wasEmperor) result.emperorPersons++;
                    if (n.generalshipCount > 0) result.generalshipPersons++;
                }

                // ---- 5. 在世人口（该姓氏当前活人）----
                result.living = CountLiving(pSurname);

                // ---- 6. 排序：在位者优先 → 帝王 → 国王 → 太守 → 姓名 ----
                result.notables = new List<Notable>(map.Values);
                result.notables.Sort(CompareNotable);
            }
            catch (Exception e)
            {
                ExtLog.Warn("SurnameDetail.Collect 异常: " + e.Message);
            }

            return result;
        }

        private static int CompareNotable(Notable a, Notable b)
        {
            int r = b.alive.CompareTo(a.alive);
            if (r != 0) return r;
            r = b.wasEmperor.CompareTo(a.wasEmperor);
            if (r != 0) return r;
            r = b.reignCount.CompareTo(a.reignCount);
            if (r != 0) return r;
            r = b.lordshipCount.CompareTo(a.lordshipCount);
            if (r != 0) return r;
            r = b.generalshipCount.CompareTo(a.generalshipCount);   // 2026-12-19：都尉
            if (r != 0) return r;
            return string.CompareOrdinal(a.name ?? string.Empty, b.name ?? string.Empty);
        }

        private static Notable GetOrAdd(Dictionary<long, Notable> pMap, long pActorId)
        {
            if (!pMap.TryGetValue(pActorId, out Notable n))
            {
                n = new Notable { actorId = pActorId };
                pMap[pActorId] = n;
            }
            return n;
        }

        // ---------------- 姓氏归属 ----------------

        /// <summary>
        /// 判断某个人物属于哪个姓氏。
        /// 优先从氏族记录取 clan_surname；否则从在世人物数据取 family_name；
        /// 都已死又无氏族记录的，返回 null（不计入）。
        /// </summary>
        private static string ResolveSurnameOfActor(long pActorId, long pClanId,
                                                    Dictionary<long, string> pCache)
        {
            if (pCache.TryGetValue(pActorId, out string cached)) return cached;

            string result = null;

            // 1) 活人：直接读 family_name
            try
            {
                Actor actor = FindActor(pActorId);
                if (actor != null && actor.data != null)
                {
                    actor.data.get(SurnameStats.KeyFamilyName, out string v, string.Empty);
                    if (!string.IsNullOrEmpty(v)) result = v;
                }
            }
            catch { }

            // 2) 氏族姓氏
            if (string.IsNullOrEmpty(result) && pClanId > 0)
            {
                try
                {
                    if (World.world != null && World.world.clans != null)
                    {
                        Clan c = World.world.clans.get(pClanId);
                        if (c != null && c.data != null)
                        {
                            c.data.get(SurnameStats.KeyClanSurname, out string cs, string.Empty);
                            if (!string.IsNullOrEmpty(cs)) result = cs;
                        }
                    }
                }
                catch { }
            }

            pCache[pActorId] = result;
            return result;
        }

        /// <summary>按 actorId 找活着的 Actor。</summary>
        private static Actor FindActor(long pActorId)
        {
            try
            {
                if (World.world == null || World.world.units == null) return null;
                return World.world.units.get(pActorId);
            }
            catch
            {
                return null;
            }
        }

        // ---------------- 名字与在世 ----------------

        private static void FillLiveInfo(Dictionary<long, Notable> pMap)
        {
            foreach (Notable n in pMap.Values)
            {
                try
                {
                    Actor actor = FindActor(n.actorId);
                    if (actor != null && actor.data != null)
                    {
                        // 只在拿到非空名字时覆盖——否则会把账本记录里已经存的名字冲掉
                        string an = actor.getName();
                        if (!string.IsNullOrEmpty(an)) n.name = an;
                        n.alive = IsAlive(actor);
                    }
                }
                catch
                {
                }

                // 名字来源优先级：在世 actor → 账本记录里已存的 → 谱系节点 → 编号兜底
                if (string.IsNullOrEmpty(n.name))
                    n.name = TryReadLedgerName(n.actorId);
                if (string.IsNullOrEmpty(n.name))
                    n.name = "#" + n.actorId;
            }
        }

        private static bool IsAlive(Actor pActor)
        {
            try
            {
                if (pActor == null) return false;
                // isAlive() 是游戏提供的扩展/成员方法，本体到处这么用
                return pActor.isAlive();
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 已死人物从谱系取名字。
        ///
        /// ═══ 原来的 bug ═══
        ///
        /// 旧实现找的是 `LineageLedger._nodes`，但本体根本没有这个字段——
        /// 谱系存在 `KinGraph _graph` 里（`_graph._nodes` 才是字典）。
        /// 于是这里永远返回 null，所有已故人物都退化成 `#12345` 这种编号。
        ///
        /// ═══ 现在 ═══
        ///
        /// 优先用本体现成接口 `ActorNameFromGraph(long, string fallback)`；
        /// 没有就退回 `_graph._nodes` 直接取。
        /// ═══
        /// </summary>
        private static string TryReadLedgerName(long pActorId)
        {
            try
            {
                Type ledger = ZfzBridge.FindType("Chinese_Name.debug.LineageLedger");
                if (ledger == null) return null;

                const BindingFlags sf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

                // ① 本体现成接口：ActorNameFromGraph(long, string)
                foreach (MethodInfo m in ledger.GetMethods(sf))
                {
                    if (m.Name != "ActorNameFromGraph") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length != 2) continue;

                    object r = m.Invoke(null, new object[] { pActorId, null });
                    string s = r as string;
                    if (!string.IsNullOrEmpty(s)) return s;
                    break;
                }

                // ② 退路：_graph._nodes
                FieldInfo graphField = ledger.GetField("_graph", sf);
                object graph = graphField != null ? graphField.GetValue(null) : null;
                if (graph == null) return null;

                FieldInfo nodesField = graph.GetType().GetField("_nodes",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object dict = nodesField != null ? nodesField.GetValue(graph) : null;
                if (dict == null) return null;

                MethodInfo tryGet = null;
                foreach (MethodInfo m in dict.GetType().GetMethods())
                {
                    if (m.Name == "TryGetValue" && m.GetParameters().Length == 2) { tryGet = m; break; }
                }
                if (tryGet == null) return null;

                object[] args = new object[] { pActorId, null };
                bool ok = (bool)tryGet.Invoke(dict, args);
                if (!ok || args[1] == null) return null;

                return ReadString(args[1], "name");
            }
            catch
            {
                return null;
            }
        }

        private static void FillReignTitles(Dictionary<long, Notable> pMap)
        {
            Type ledger = ZfzBridge.FindType("Chinese_Name.debug.LineageLedger");
            if (ledger == null) return;

            MethodInfo collect = null;
            const BindingFlags sf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            foreach (MethodInfo m in ledger.GetMethods(sf))
            {
                if (m.Name == "CollectReignTitles" && m.GetParameters().Length == 2) { collect = m; break; }
            }
            if (collect == null) return;

            foreach (Notable n in pMap.Values)
            {
                try
                {
                    var titles = new List<string>();
                    collect.Invoke(null, new object[] { n.actorId, titles });
                    if (titles.Count > 0)
                    {
                        int take = Math.Min(3, titles.Count);
                        n.titles = titles.GetRange(0, take);
                    }
                }
                catch
                {
                }
            }
        }

        // ---------------- 在世人口 ----------------

        private static int CountLiving(string pSurname)
        {
            int n = 0;
            try
            {
                if (World.world == null || World.world.units == null) return 0;
                List<Actor> units = World.world.units.units_only_alive;
                if (units == null) return 0;

                for (int i = 0; i < units.Count; i++)
                {
                    Actor a = units[i];
                    if (a == null || a.data == null) continue;
                    if (a.asset != null && a.asset.is_boat) continue;
                    try
                    {
                        a.data.get(SurnameStats.KeyFamilyName, out string v, string.Empty);
                        if (v == pSurname) n++;
                    }
                    catch { }
                }
            }
            catch { }
            return n;
        }

        // ---------------- 反射工具 ----------------

        private static IEnumerable<object> InvokeList(MethodInfo pMethod)
        {
            object raw = null;
            try { raw = pMethod.Invoke(null, null); }
            catch (Exception e)
            {
                ExtLog.Debug("InvokeList " + pMethod.Name + " 失败: " + (e.InnerException ?? e).Message);
                return new object[0];
            }

            if (raw == null) return new object[0];
            var list = new List<object>();
            var enumerable = raw as IEnumerable;
            if (enumerable == null) return list;

            foreach (object o in enumerable)
            {
                if (o != null) list.Add(o);
            }
            return list;
        }

        private static long ReadLong(object pObj, string pField)
        {
            try
            {
                FieldInfo f = pObj.GetType().GetField(pField,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return -1L;
                object v = f.GetValue(pObj);
                return v == null ? -1L : Convert.ToInt64(v);
            }
            catch
            {
                return -1L;
            }
        }

        private static string ReadString(object pObj, string pField)
        {
            try
            {
                FieldInfo f = pObj.GetType().GetField(pField,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return null;
                return f.GetValue(pObj) as string;
            }
            catch
            {
                return null;
            }
        }
    }
}
