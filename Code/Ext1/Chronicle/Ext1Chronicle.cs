using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.Cities;

namespace ZongFaZhiExt.Chronicle
{
    /// <summary>
    /// 需求12：扩展事件写入国史 / 编年，并同步屏幕飞字。
    ///
    /// ═══ 写入位置 ═══
    ///
    /// ChronicleEvents.Register(Kingdom, year, kind, text) 内部会：
    ///   ① 取该国当前 ReignRecord（本纪）
    ///   ② 往它的 events 列表 Add 一条 ReignEvent
    ///   ③ FlushChronicle() 落盘
    ///
    /// 所以这一条调用同时进了「本纪」和「国史」，
    /// 与宗法制自己记事件走的是同一条路径。
    ///
    /// kind 用 ReignEvent 的标准分类：
    ///   territory 疆域 / revolt 内乱 / plot 构乱 / law 法理 / war 战事
    ///
    /// 文案一律文言，与宗法制国史风格一致。
    /// ═══
    /// </summary>
    internal static class Ext1Chronicle
    {
        private static bool _ready;

        // 反射缓存
        private static MethodInfo _miRegister;      // ChronicleEvents.Register(Kingdom, int, string, string)
        private static MethodInfo _miRecordCountryEvent;   // LineageLedger.RecordCountryEvent（15 参）→ 全史/简报
        private static MethodInfo _miRecordDisplacement;   // LineageLedger.RecordDisplacement（8 参）→ 列传「遭际」
        private static MethodInfo _miRecordDeed;           // LineageLedger.RecordDeed（7 参）→ 列传「事迹」

        // 诊断
        public static int Recorded;
        public static int FullRecorded;
        public static int DeedsRecorded;
        private static int _deedLogs;
        private static readonly Dictionary<long, int> _lastRaidChronYear = new Dictionary<long, int>();

        // ═══════════ 初始化 ═══════════

        private static void EnsureReady()
        {
            if (_ready) return;
            _ready = true;

            try
            {
                Type tEvents = ZfzBridge.FindType("Chinese_Name.debug.ChronicleEvents");
                if (tEvents != null)
                {
                    // Register(Kingdom, int, string, string)
                    foreach (MethodInfo m in tEvents.GetMethods(
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                    {
                        if (m.Name != "Register") continue;
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length == 4 && ps[0].ParameterType.Name == "Kingdom"
                            && ps[1].ParameterType == typeof(int)
                            && ps[2].ParameterType == typeof(string)
                            && ps[3].ParameterType == typeof(string))
                        {
                            _miRegister = m;
                            break;
                        }
                    }

                    if (_miRegister == null)
                        ExtLog.Warn("Ext1Chronicle: 未找到 ChronicleEvents.Register(Kingdom,int,string,string)");
                    else
                        ExtLog.Info("Ext1Chronicle: 已就绪（国史写入 + 屏幕飞字）");
                }
                else
                {
                    ExtLog.Warn("Ext1Chronicle: 未找到 ChronicleEvents");
                }
            }
            catch (Exception e)
            {
                ExtLog.Warn("Ext1Chronicle 初始化失败: " + e.Message);
            }

            // ── 全史 / 史官简报：LineageLedger.RecordCountryEvent（15 参，照 OpinionSystem 的反射）──
            try
            {
                Type tLedger = ZfzBridge.FindType("Chinese_Name.debug.LineageLedger");
                if (tLedger == null)
                    ExtLog.Warn("Ext1Chronicle: 未找到 LineageLedger（全史/简报不记）");
                else
                {
                    _miRecordCountryEvent = ZfzBridge.FindMethod(tLedger, "RecordCountryEvent", 15);
                    if (_miRecordCountryEvent == null)
                        ExtLog.Warn("Ext1Chronicle: 未找到 LineageLedger.RecordCountryEvent（全史/简报不记）");
                    else
                        ExtLog.Info("Ext1Chronicle: 已接全史/简报（LineageLedger.RecordCountryEvent）");

                    _miRecordDisplacement = ZfzBridge.FindMethod(tLedger, "RecordDisplacement", 8);
                    if (_miRecordDisplacement == null)
                        ExtLog.Warn("Ext1Chronicle: 未找到 LineageLedger.RecordDisplacement（被掠→列传不记）");
                    else
                        ExtLog.Info("Ext1Chronicle: 已接被掠事实（LineageLedger.RecordDisplacement → 列传）");

                    _miRecordDeed = ZfzBridge.FindMethod(tLedger, "RecordDeed", 7);
                    if (_miRecordDeed == null)
                        ExtLog.Warn("Ext1Chronicle: 未找到 LineageLedger.RecordDeed（列传事迹不记）");
                    else
                        ExtLog.Info("Ext1Chronicle: 已接人物事迹（LineageLedger.RecordDeed → 列传「事迹」）");
                }
            }
            catch (Exception e)
            {
                ExtLog.Warn("Ext1Chronicle: 全史接线失败 " + e.Message);
            }
        }

        // ═══════════ 核心：记一条事件 ═══════════

        /// <summary>
        /// 记录一条扩展事件到本纪/国史。
        ///
        /// pKind      本纪分类（territory/revolt/plot/law/war）
        /// pClassical 文言
        /// </summary>
        public static void Log(Kingdom pKingdom, string pKind, string pClassical, int pYear = -1)
        {
            EnsureReady();

            try
            {
                // ── 国史：文言 ──
                if (pKingdom != null && !string.IsNullOrEmpty(pClassical))
                {
                    // Annual fiscal capture already knows its accounting year; do not let a tick
                    // crossing New Year attach the entry to the following reign/year.
                    int year = pYear > 0 ? pYear : Date.getCurrentYear();

                    if (_miRegister != null)
                    {
                        _miRegister.Invoke(null, new object[] { pKingdom, year, pKind, pClassical });
                        Recorded++;
                    }
                }
            }
            catch (Exception e)
            {
                ExtLog.Debug("Ext1Chronicle.Log 国史写入失败: " + e.Message);
            }


        }

        /// <summary>
        /// 城市消亡：写入故国当任的本纪，实录同源同条；无活王时挂账本最后一任。
        /// 只收真正失去城市（城空转中立、直接移除）的事件；城陷易主另走 CityLost/CityTaken，不在这里重复。
        /// </summary>
        public static bool CityPerished(Kingdom pKingdom, City pCity, string pReason)
        {
            try
            {
                if (pKingdom == null || pCity == null) return false;
                string cn = string.Empty;
                try { cn = (pCity.name ?? string.Empty).Trim(); } catch { }
                if (cn.Length == 0) return false;

                string reason = pReason ?? string.Empty;
                string text = reason == "orphan" ? cn + "无主，遂废。"
                            : reason == "removed" ? cn + "废。"
                            : cn + "无人，遂废。";
                int year = Date.getCurrentYear();
                if (year <= 0) return false;

                bool ok = Chinese_Name.debug.ChronicleEvents.Register(
                    pKingdom, year, Chinese_Name.debug.ReignEvent.TERRITORY, text,
                    Chinese_Name.debug.ReignTag.CityPerished);
                if (!ok)
                    ok = Chinese_Name.debug.ChronicleEvents.RegisterToLastRecord(
                        pKingdom, year, Chinese_Name.debug.ReignEvent.TERRITORY, text,
                        Chinese_Name.debug.ReignTag.CityPerished);
                return ok;
            }
            catch (Exception e)
            {
                ExtLog.Debug("Ext1Chronicle.CityPerished: " + e.Message);
                return false;
            }
        }

        /// <summary>已停用：不再用屏幕飞字，事件只写本纪/国史。</summary>
        [Obsolete("飞字已停用，事件只写本纪")]
        public static void ShowTip(string pText) { }

        // ═══════════ 2026-12-18 官僚：任免·迁谪（国史 + 列传）═══════════
        //   列传文本 = 谓语部分（DeedLine 会自动加「人名」前缀 + 「。」）。

        /// <summary>任官：2026-12-18 起不再写列传（治绩段 LordshipRecord 已有「为X城太守」，再写「任X城太守」即重复）。保留空方法以兼容旧调用。</summary>
        public static void OfficeAppoint(Kingdom pKingdom, City pCity, long pActorId, string pActorName, bool pDirect)
        {
        }

        /// <summary>迁：考课甲等，自他城迁任。</summary>
        public static void OfficePromote(Kingdom pKingdom, City pTo, long pActorId, string pName, string pFromCity)
        {
            if (pTo == null) return;
            Log(pKingdom, "office", $"{pName}以考课甲等，自{pFromCity}迁任{pTo.name}太守。");
            RecordDeed(pActorId, pName, pKingdom, pTo, "office", $"以考课甲等，自{pFromCity}迁任{pTo.name}");
        }

        /// <summary>贬：考课丁等，左迁。</summary>
        public static void OfficeDemote(Kingdom pKingdom, City pTo, long pActorId, string pName, string pFromCity)
        {
            if (pTo == null) return;
            Log(pKingdom, "office", $"{pName}考课居下，自{pFromCity}左迁{pTo.name}太守。");
            RecordDeed(pActorId, pName, pKingdom, pTo, "office", $"考课居下，自{pFromCity}左迁{pTo.name}");
        }

        /// <summary>罢：连二丁罢免。</summary>
        public static void OfficeDismiss(Kingdom pKingdom, City pCity, long pActorId, string pName, string pReason)
        {
            if (pCity == null) return;
            Log(pKingdom, "office", $"{pName}为{pCity.name}太守，{pReason}，罢。");
            RecordDeed(pActorId, pName, pKingdom, pCity, "office", $"{pReason}，罢");
        }

        /// <summary>满任：九年任满离任。</summary>
        public static void OfficeTermEnd(Kingdom pKingdom, City pCity, long pActorId, string pName)
        {
            if (pCity == null) return;
            Log(pKingdom, "office", $"{pName}为{pCity.name}太守九年，任满离任。");
            RecordDeed(pActorId, pName, pKingdom, pCity, "office", $"守{pCity.name}九年，任满离任");
        }

        /// <summary>改土归流：藩属/羁縻升直属，改派流官（旧土官/新流官 各记一条列传）。</summary>
        public static void OfficeConvert(Kingdom pKingdom, City pCity, bool pChanged,
            long pOldId, string pOldName, long pNewId, string pNewName)
        {
            if (pCity == null) return;
            Log(pKingdom, "office", pChanged
                ? $"{pCity.name}归化既久，改土归流，以{pNewName}为太守，代土官{pOldName}。"
                : $"{pCity.name}归化既久，改土归流，土官{pOldName}留任。");
            RecordDeed(pOldId, pOldName, pKingdom, pCity, "office", pChanged
                ? "改土归流，卸土官任"
                : "改土归流，留任太守");
            if (pChanged) RecordDeed(pNewId, pNewName, pKingdom, pCity, "office", $"以改土归流，任{pCity.name}流官");
        }

        /// <summary>削流为土：直属降藩属/羁縻，改用土官。</summary>
        public static void OfficeDowngrade(Kingdom pKingdom, City pCity, long pActorId, string pName)
        {
            if (pCity == null) return;
            Log(pKingdom, "office", $"{pCity.name}由直属降为藩属，复以本地{pName}为土官。");
            RecordDeed(pActorId, pName, pKingdom, pCity, "office", "削流为土，仍为土官");
        }

        // ═══════════ 城市档位事件 ═══════════

        /// <summary>
        /// 统一的档位变化入口：按升降方向选文案。
        /// </summary>
        public static void TierChanged(Kingdom pKingdom, City pCity,
                                       Cities.CityTier pOld, Cities.CityTier pNew)
        {
            if (pCity == null) return;

            string from = Cities.CityNaturalization.TierName(pOld);
            string to = Cities.CityNaturalization.TierName(pNew);

            int o = (int)pOld, n = (int)pNew;

            try
            {
                if (n == 2)                       // → 羁縻
                    TierJimi(pKingdom, pCity, from);
                else if (o == 2)                  // 羁縻 → 其他
                    TierReturn(pKingdom, pCity, to);
                else if (n < o)                   // 直属 ← 藩属
                    TierUp(pKingdom, pCity, from, to);
                else                              // 藩属 ← 直属
                    TierDown(pKingdom, pCity, from, to);
            }
            catch (Exception e)
            {
                ExtLog.Debug("Ext1Chronicle.TierChanged: " + e.Message);
            }
        }

        public static void TierUp(Kingdom k, City c, string fromTier, string toTier)
        {
            Log(k, "territory",
                $"{c.name}归化既久，自{fromTier}升为{toTier}。");
        }

        public static void TierDown(Kingdom k, City c, string fromTier, string toTier)
        {
            Log(k, "territory",
                $"{c.name}离心渐显，自{fromTier}降为{toTier}。");
        }

        public static void TierJimi(Kingdom k, City c, string fromTier)
        {
            Log(k, "territory",
                $"{c.name}不服王化，自{fromTier}沦为羁縻。");
        }

        public static void TierReturn(Kingdom k, City c, string toTier)
        {
            Log(k, "territory",
                $"{c.name}慕义来归，改隶{toTier}。");
        }

        // ═══════════ 叛乱事件 ═══════════

        public static void RebellionOutbreak(Kingdom k, City c)
        {
            Log(k, "revolt",
                $"{c.name}叛，自立为国。");
        }

        public static void RebellionQuelled(Kingdom k, City c)
        {
            Log(k, "revolt",
                $"{c.name}之乱平。");
        }

        // ═══════════ 都尉叛乱事件 ═══════════

        public static void OfficerConspire(Kingdom k, City c, string officer, string leader, string pRelation = null)
        {
            string rel = string.IsNullOrEmpty(pRelation) ? "善" : pRelation;
            Log(k, "plot",
                $"都尉{officer}与太守{leader}{rel}，唆其叛，{c.name}遂反。");
        }

        public static void OfficerRevolt(Kingdom k, City c, string officer, string leader)
        {
            Log(k, "plot",
                $"都尉{officer}反，攻太守{leader}。");
        }

        public static void OfficerKillLeader(Kingdom k, City c, string officer, string leader)
        {
            Log(k, "revolt",
                $"都尉{officer}弑太守{leader}，据{c.name}自立。");
        }

        public static void OfficerSlain(Kingdom k, City c, string officer)
        {
            Log(k, "revolt",
                $"都尉{officer}为众所杀，{c.name}之乱遂定。");
        }

        // ═══════════ 帝制事件 ═══════════

        public static void AreaEmperor(Kingdom k, string areaName)
        {
            Log(k, "law",
                $"{k.name}据{areaName}之区，僭号称帝。");
        }

        public static void MultiEmperor(Kingdom k, string otherName)
        {
            Log(k, "law",
                $"天下二帝并立，{k.name}与{otherName}争天命。");
        }

        public static void LostArea(Kingdom k, string areaName)
        {
            Log(k, "law",
                $"帝失{areaName}之区，天命去矣。");
        }

        public static void OrthodoxWar(Kingdom k, string otherName, string areaName)
        {
            Log(k, "war",
                $"二帝争正统，{k.name}与{otherName}战于{areaName}。");
        }


        // ═══════════ 全史 / 史官简报（2026-12-15 补：与「本纪」并行）═══════════

        /// <summary>
        /// 往 LineageLedger.RecordCountryEvent 记一条（→ 国史事件表 + 世界全史 + 史官简报）。
        /// pKind 用 CountryEventKind 里的 String（Reparations / PeaceTreaty / Colony* / Stronghold* / RaidSacked / Renamed / Note …）。
        /// pNote 必须是完整成句（全史正文直接取 note）；同国同年同 kind 同对同城会按幂等键去重。
        /// </summary>
        internal static void RecordCountry(Kingdom pKingdom, string pKind, string pNote,
            Kingdom pRelated = null, City pCity = null,
            string pOldName = null, string pNewName = null, int pYear = -1)
        {
            if (pKingdom == null || string.IsNullOrEmpty(pKind) || string.IsNullOrEmpty(pNote)) return;
            EnsureReady();
            if (_miRecordCountryEvent == null) return;

            try
            {
                int year = pYear;
                if (year <= 0)
                {
                    try { year = Date.getCurrentYear(); } catch { year = 0; }
                }

                long relatedId = pRelated != null ? pRelated.getID() : -1L;
                string relatedName = pRelated != null ? (pRelated.name ?? string.Empty) : string.Empty;
                long cityId = pCity != null ? pCity.getID() : -1L;
                string cityName = pCity != null ? (pCity.name ?? string.Empty) : string.Empty;
                string newName = string.IsNullOrEmpty(pNewName) ? (pKingdom.name ?? string.Empty) : pNewName;

                _miRecordCountryEvent.Invoke(null, new object[]
                {
                    pKingdom.getID(),
                    pKind,
                    year,
                    relatedId,
                    cityId,
                    cityName,
                    pOldName ?? string.Empty,
                    newName,
                    pNote,
                    relatedName,
                    -1,
                    -1L,
                    -1L,
                    null,
                    -1L
                });
                FullRecorded++;
            }
            catch (Exception e)
            {
                ExtLog.Debug("Ext1Chronicle.RecordCountry: " + e.Message);
            }
        }

        /// <summary>金钱外交：把战后处置写进全史/简报（本纪由 MoneyDiplomacySystem 自己 Log）。</summary>
        public static void RecordDiplomacy(Kingdom pKingdom, string pKind, string pNote, Kingdom pRelated = null, City pCity = null)
        {
            RecordCountry(pKingdom, pKind, pNote, pRelated, pCity);
        }

        // ═══════════ 殖民地（2026-12-15）═══════════

        /// <summary>置殖民地：宗主国本纪 + 全史/简报（主体=殖民地）。</summary>
        public static void ColonyFounded(Kingdom pSuzerain, Kingdom pColony, City pCity, bool pFromConquest, string pFounder, long pFounderId = -1L)
        {
            try
            {
                if (pSuzerain == null || pColony == null) return;
                string suz = pSuzerain.name;
                string col = pColony.name;
                string cname = pCity != null ? pCity.name : "?";
                string f = string.IsNullOrEmpty(pFounder) ? "" : ("，命" + pFounder + "守之");

                Log(pSuzerain, "territory", $"以{cname}为殖民地{f}。");
                RecordCountry(pColony, "ColonyFounded",
                    $"{suz}以{cname}为殖民地{f}，号曰{col}。", pSuzerain, pCity);
                if (pFounderId >= 0 && !string.IsNullOrEmpty(pFounder))
                {
                    string colShort = col.EndsWith("殖民地") ? col.Substring(0, col.Length - 3) : col;
                    RecordDeed(pFounderId, pFounder, pColony, pCity, "colony", $"受命守{cname}，为{colShort}殖民地");
                }
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.ColonyFounded: " + e.Message); }
        }

        /// <summary>殖民续约（每 25 年）：宗主国本纪 + 全史/简报。</summary>
        public static void ColonyRenewed(Kingdom pSuzerain, Kingdom pColony, int pFee, int pTermTax, int pUnrest)
        {
            try
            {
                if (pSuzerain == null || pColony == null) return;
                string suz = pSuzerain.name;
                string col = pColony.name;

                Log(pSuzerain, "territory", $"殖民地{col}输金{CnNum(pFee)}，复盟二十五年。");
                RecordCountry(pColony, "ColonyRenewed",
                    $"{col}输金{CnNum(pFee)}于{suz}，复盟二十五年（本期限纳贡{CnNum(pTermTax)}）。", pSuzerain);
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.ColonyRenewed: " + e.Message); }
        }

        /// <summary>殖民地独立：新朝本纪（脱宋主自立）+ 宗主国本纪（失一殖民地）+ 全史/简报。</summary>
        public static void ColonyIndependent(Kingdom pColony, Kingdom pSuzerain, string pOldName, string pWhy)
        {
            try
            {
                if (pColony == null) return;
                string col = pColony.name;
                string old = string.IsNullOrEmpty(pOldName) ? col : pOldName;
                string suz = pSuzerain != null ? pSuzerain.name : "宗主国";
                string why = string.IsNullOrEmpty(pWhy) ? "去宗主国" : pWhy;

                // 本纪：殖民地（新朝）
                Log(pColony, "territory", $"脱{suz}而自立。");
                // 本纪：宗主国（若尚在）
                if (pSuzerain != null)
                    Log(pSuzerain, "territory", $"殖民地{old}去，自立为国（{why}）。");

                RecordCountry(pColony, "ColonyAbandoned",
                    $"{old}去{suz}，自立为国（{why}）。", pSuzerain);
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.ColonyIndependent: " + e.Message); }
        }

        /// <summary>殖民地离心已深（本期限离心分首次 ≥ 12）：本纪一条（到期将拒续）。</summary>
        public static void ColonyUnrest(Kingdom pColony, int pUnrest)
        {
            try
            {
                if (pColony == null) return;
                Log(pColony, "territory", $"离心已深（{pUnrest}），不复愿为殖民地。");
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.ColonyUnrest: " + e.Message); }
        }

        // ═══════════ 据点（2026-12-15）═══════════

        public static void StrongholdFounded(Kingdom pKingdom, City pCity)
        {
            try
            {
                if (pKingdom == null || pCity == null) return;
                string cn = "";
                try { cn = pCity.name ?? ""; } catch { }
                if (string.IsNullOrEmpty(cn)) return;

                long pid; string pname;
                Actor a = PersonOf(pCity, pKingdom, out pid, out pname);
                string who = string.IsNullOrEmpty(pname) ? "" : ((LeaderOf(pCity) != null ? "太守" : "王") + pname);
                // 据点命名后城名已带「据点」后缀（「雍城据点」）→ 记「于雍城筑据点」，避免「于雍城据点筑据点」
                string cnBase = cn.EndsWith("据点") ? cn.Substring(0, cn.Length - 2) : cn;

                if (who.Length > 0)
                {
                    Log(pKingdom, "territory", $"命{who}于{cnBase}筑据点。");
                    RecordCountry(pKingdom, "StrongholdFounded", $"{pKingdom.name}命{who}于{cnBase}筑据点。", null, pCity);
                }
                else
                {
                    Log(pKingdom, "territory", $"于{cnBase}筑据点。");
                    RecordCountry(pKingdom, "StrongholdFounded", $"{pKingdom.name}于{cnBase}筑据点。", null, pCity);
                }
                if (a != null) RecordDeed(pid, pname, pKingdom, pCity, "stronghold", $"于{cnBase}筑据点，守之");
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.StrongholdFounded: " + e.Message); }
        }

        public static void StrongholdAbandoned(Kingdom pKingdom, City pCity, string pReason)
        {
            try
            {
                if (pKingdom == null) return;
                string cn = pCity != null ? (pCity.name ?? "") : "?";
                string why = string.IsNullOrEmpty(pReason) ? "粮尽" : pReason;

                Log(pKingdom, "territory", $"{cn}粮尽，军民撤归，遂弃之。");
                RecordCountry(pKingdom, "StrongholdAbandoned", $"{pKingdom.name}弃据点{cn}（{why}）。", null, pCity);
                long pid; string pname;
                if (pCity != null && PersonOf(pCity, pKingdom, out pid, out pname) != null)
                    RecordDeed(pid, pname, pKingdom, pCity, "stronghold", $"守{cn}粮尽，弃之");
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.StrongholdAbandoned: " + e.Message); }
        }

        public static void StrongholdRevolt(Kingdom pKingdom, City pCity)
        {
            try
            {
                if (pKingdom == null || pCity == null) return;
                string cn = "";
                try { cn = pCity.name ?? ""; } catch { }
                if (string.IsNullOrEmpty(cn)) return;
                Log(pKingdom, "revolt", $"{cn}据点叛，遂为农耕之城。");
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.StrongholdRevolt: " + e.Message); }
        }

        /// <summary>据点哗变（2026-12-15）：本纪一条（pKind = revolt / law）。</summary>
        public static void StrongholdMutiny(Kingdom pKingdom, City pCity, string pText, string pKind = "revolt")
        {
            try
            {
                if (pKingdom == null || string.IsNullOrEmpty(pText)) return;
                Log(pKingdom, string.IsNullOrEmpty(pKind) ? "revolt" : pKind, pText);
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.StrongholdMutiny: " + e.Message); }
        }

        // ═══════════ 商业城邦 / 游牧（2026-12-15）═══════════

        public static void CommercialFounded(Kingdom pKingdom)
        {
            try
            {
                if (pKingdom == null) return;
                long pid; string pname;
                if (PersonOf(pKingdom, out pid, out pname) != null)
                {
                    Log(pKingdom, "law", $"王{pname}立国，为商业城邦。");
                    RecordCountry(pKingdom, "Note", $"{pKingdom.name}立国，为商业城邦（王{pname}）。");
                    RecordDeed(pid, pname, pKingdom, null, "commercial", "立国为商业城邦");
                }
                else
                {
                    Log(pKingdom, "law", $"{pKingdom.name}立国，为商业城邦。");
                    RecordCountry(pKingdom, "Note", $"{pKingdom.name}立国，为商业城邦。");
                }
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.CommercialFounded: " + e.Message); }
        }

        public static void CommercialCityFounded(Kingdom pKingdom, string pCityName)
        {
            try
            {
                if (pKingdom == null) return;
                string cn = string.IsNullOrEmpty(pCityName) ? "新城" : pCityName;
                long pid; string pname;
                if (PersonOf(pKingdom, out pid, out pname) != null)
                {
                    Log(pKingdom, "law", $"王{pname}于{cn}置商业之城，商旅辐辏。");
                    RecordDeed(pid, pname, pKingdom, null, "commercial", $"于{cn}置商业之城");
                }
                else Log(pKingdom, "law", $"{cn}商旅辐辏，遂为商业之城。");
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.CommercialCityFounded: " + e.Message); }
        }

        public static void NomadAbandon(Kingdom pKingdom, string pVictim, string pTarget, int pMoved,
                                        long pLeaderId = -1L, string pLeaderName = null)
        {
            try
            {
                if (pKingdom == null) return;
                long lid = pLeaderId;
                string lname = pLeaderName ?? string.Empty;
                if (lid < 0 || string.IsNullOrEmpty(lname))
                {
                    Actor k = KingOf(pKingdom);
                    if (k != null) { lid = k.getID(); lname = k.name ?? string.Empty; }
                }
                bool has = lid >= 0 && !string.IsNullOrEmpty(lname);
                if (has)
                {
                    Log(pKingdom, "territory", $"{lname}率众弃{pVictim}城，徙{pMoved}人于{pTarget}。");
                    RecordDeed(lid, lname, pKingdom, null, "nomad", $"弃{pVictim}城，徙{pMoved}人于{pTarget}");
                }
                else
                    Log(pKingdom, "territory", $"游牧弃{pVictim}城，徙{pMoved}人于{pTarget}。");
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.NomadAbandon: " + e.Message); }
        }

        // ═══════════ 国号变化 / 重名改号（2026-12-15）═══════════

        /// <summary>国号变化（商业/游牧/殖民地/恢复原名）：国史 Renamed + 本纪 law。</summary>
        public static void RenameCountry(Kingdom pKingdom, string pOldName, string pNewName, string pNote = null)
        {
            try
            {
                if (pKingdom == null || string.IsNullOrEmpty(pNewName)) return;
                string old = pOldName ?? "";
                string note = string.IsNullOrEmpty(pNote)
                    ? $"改国号曰{pNewName}。"
                    : pNote;
                Log(pKingdom, "law", string.IsNullOrEmpty(old) ? $"改国号曰{pNewName}。" : $"改国号曰{pNewName}（旧号{old}）。");
                RecordCountry(pKingdom, "Renamed", note, null, null, old, pNewName);
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.RenameCountry: " + e.Message); }
        }

        /// <summary>国号重名 → 加方位前缀改号（国号唯一性）：国史 Renamed + 本纪 law。</summary>
        public static void NameDisambiguated(Kingdom pKingdom, string pOldName, string pNewName)
        {
            try
            {
                if (pKingdom == null || string.IsNullOrEmpty(pNewName)) return;
                string old = pOldName ?? "";
                Log(pKingdom, "law", $"国号与{old}重，改曰{pNewName}。");
                RecordCountry(pKingdom, "Renamed", $"国号与{old}重，改曰{pNewName}。", null, null, old, pNewName);
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.NameDisambiguated: " + e.Message); }
        }

        // ═══════════ 劫掠（2026-12-15）═══════════

        public static void RaidSacked(Kingdom pRaider, Kingdom pVictim, City pRaiderCity, City pVictimCity,
                                      int pGold, int pHouses, int pPeople,
                                      long pLeaderId = -1L, string pLeaderName = null)
        {
            try
            {
                if (pRaider == null || pVictim == null) return;
                // 只记「重大劫掠」：掠财富≥10 或 毁屋≥10 或 掠人≥5
                if (pGold < 10 && pHouses < 10 && pPeople < 5) return;

                int year = 0;
                try { year = Date.getCurrentYear(); } catch { }

                // 限流：每个掠夺国每年至多 1 条
                long rid = pRaider.getID();
                int last;
                if (_lastRaidChronYear.TryGetValue(rid, out last) && last == year) return;
                _lastRaidChronYear[rid] = year;

                string vc = pVictimCity != null ? pVictimCity.name : "?";
                string rn = pRaider.name;
                string vn = pVictim.name;

                // 主事者：太守（RaidSystem 传 pRaid.leaderId / 名）；缺则临场取太守
                long lid = pLeaderId;
                string lname = pLeaderName ?? string.Empty;
                if (lid < 0)
                {
                    Actor ld = LeaderOf(pRaiderCity);
                    if (ld != null) { lid = ld.getID(); lname = ld.name ?? string.Empty; }
                }
                bool hasLead = lid >= 0 && !string.IsNullOrEmpty(lname);
                string leadT = hasLead ? "太守" + lname : "";

                if (hasLead)
                {
                    Log(pRaider, "war", $"{leadT}入寇{vc}，掠财富{CnNum(pGold)}、毁屋{CnNum(pHouses)}。");
                    RecordCountry(pRaider, "RaidSacked",
                        $"{rn}{leadT}入寇{vn}之{vc}，掠财富{CnNum(pGold)}、毁屋{CnNum(pHouses)}、掠人{CnNum(pPeople)}。",
                        pVictim, pVictimCity);
                    RecordDeed(lid, lname, pRaider, pRaiderCity, "raid",
                        $"率众入寇{vn}之{vc}，掠财富{CnNum(pGold)}、毁屋{CnNum(pHouses)}、掠人{CnNum(pPeople)}");
                }
                else
                {
                    Log(pRaider, "war", $"入寇{vc}，掠财富{CnNum(pGold)}、毁屋{CnNum(pHouses)}。");
                    RecordCountry(pRaider, "RaidSacked",
                        $"{rn}入寇{vn}之{vc}，掠财富{CnNum(pGold)}、毁屋{CnNum(pHouses)}、掠人{CnNum(pPeople)}。",
                        pVictim, pVictimCity);
                }
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.RaidSacked: " + e.Message); }
        }

        // ═══════════ 据点扩城 / 盟约瓦解 / 游牧始牧 / 徙民 / 赈灾 / 被掠（2026-12-16 晚）═══════════

        /// <summary>据点满 10 年扩为城市（普通县邑 → 本纪 + 全史 StrongholdUpgraded）；商业国据点升级为殖民地只补本纪（全史已有 ColonyFounded）。</summary>
        public static void StrongholdUpgraded(Kingdom pKingdom, string pOldName, City pCity, bool pIsColony, string pColonyName = null)
        {
            try
            {
                if (pKingdom == null || pCity == null) return;
                string old = string.IsNullOrEmpty(pOldName) ? (pCity.name ?? "?") : pOldName;
                if (pIsColony)
                {
                    string col = pColonyName == null ? string.Empty : pColonyName.Trim();
                    Log(pKingdom, "territory", col.Length > 0 ? $"{old}筑城十载，改置殖民地，号曰{col}。" : $"{old}筑城十载，改置殖民地。");
                    long pid0; string pname0;
                    if (PersonOf(pCity, pKingdom, out pid0, out pname0) != null)
                        RecordDeed(pid0, pname0, pKingdom, pCity, "stronghold", $"筑{old}十载，改置殖民地");
                    return;
                }
                string text = $"{old}筑城十载，扩为县邑。";
                Log(pKingdom, "territory", text);
                RecordCountry(pKingdom, "StrongholdUpgraded", text, null, pCity);
                long pid; string pname;
                if (PersonOf(pCity, pKingdom, out pid, out pname) != null)
                    RecordDeed(pid, pname, pKingdom, pCity, "stronghold", $"守{old}十载，扩为县邑");
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.StrongholdUpgraded: " + e.Message); }
        }

        /// <summary>盟约瓦解：各成员本纪（diplomacy）+ 全史/简报一条（复用 AllianceBroken kind，不新增本体 kind）。</summary>
        public static void AllianceCollapsed(Kingdom pFirst, string pAllianceName, List<Kingdom> pMembers)
        {
            try
            {
                if (pFirst == null || pAllianceName == null) return;
                string name = pAllianceName;
                List<Kingdom> others = new List<Kingdom>();
                if (pMembers != null)
                {
                    for (int i = 0; i < pMembers.Count; i++)
                    {
                        Kingdom k = pMembers[i];
                        if (k == null || k.data == null || k == pFirst) continue;
                        others.Add(k);
                    }
                }
                string otherNames = string.Empty;
                for (int i = 0; i < others.Count && i < 3; i++)
                {
                    if (otherNames.Length > 0) otherNames += "、";
                    otherNames += others[i].name;
                }
                string note = otherNames.Length > 0
                    ? $"{name}之盟瓦解，{pFirst.name}与{otherNames}各自为政。"
                    : $"{name}之盟瓦解，{pFirst.name}等各自为政。";

                Log(pFirst, "diplomacy", $"{name}之盟瓦解，各自为政。");
                for (int i = 0; i < others.Count && i < 3; i++)
                    Log(others[i], "diplomacy", $"{name}之盟瓦解，各自为政。");

                RecordCountry(pFirst, "AllianceBroken", note, others.Count > 0 ? others[0] : null);
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.AllianceCollapsed: " + e.Message); }
        }

        /// <summary>游牧建国初始畜群（本纪 territory）。</summary>
        public static void NomadHerdFounded(Kingdom pKingdom, string pSpecies, int pCount)
        {
            try
            {
                if (pKingdom == null || pCount <= 0) return;
                string sp = SpeciesName(pSpecies);
                long pid; string pname;
                if (PersonOf(pKingdom, out pid, out pname) != null)
                {
                    Log(pKingdom, "territory", $"王{pname}立国，始牧{sp}{CnNum(pCount)}头。");
                    RecordDeed(pid, pname, pKingdom, null, "nomad", $"立国始牧{sp}{CnNum(pCount)}头");
                }
                else Log(pKingdom, "territory", $"{pKingdom.name}建国，始牧{sp}{CnNum(pCount)}头。");
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.NomadHerdFounded: " + e.Message); }
        }

        private static string SpeciesName(string pId)
        {
            switch (pId)
            {
                case "sheep": return "羊";
                case "cow": return "牛";
                case "pig": return "猪";
                case "chicken": return "鸡";
                case "goat": return "山羊";
                case "horse": return "马";
                default: return "牲畜";
            }
        }

        /// <summary>徙民（≥10 人，本纪 people）。</summary>
        public static void Migration(Kingdom pKingdom, string pFromCity, string pToCity, int pCount)
        {
            try
            {
                if (pKingdom == null || pCount < 10) return;
                string from = pFromCity ?? string.Empty;
                string to = pToCity ?? string.Empty;
                string text = from.Length > 0
                    ? $"自{from}徙{CnNum(pCount)}人于{to}。"
                    : $"徙{CnNum(pCount)}人于{to}。";
                Log(pKingdom, "people", text);
                long pid; string pname;
                if (PersonOf(pKingdom, out pid, out pname) != null)
                    RecordDeed(pid, pname, pKingdom, null, "people", from.Length > 0 ? $"徙{CnNum(pCount)}人自{from}于{to}" : $"徙{CnNum(pCount)}人于{to}");
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.Migration: " + e.Message); }
        }

        /// <summary>赈灾调粮（≥50 单位，本纪 disaster）。</summary>
        public static void ReliefGrain(Kingdom pKingdom, string pFromCity, string pToCity, int pAmount)
        {
            try
            {
                if (pKingdom == null || pAmount < 50) return;
                Log(pKingdom, "disaster", $"{pFromCity}调粟{CnNum(pAmount)}于{pToCity}以赈乏。");
                long pid; string pname;
                if (PersonOf(pKingdom, out pid, out pname) != null)
                    RecordDeed(pid, pname, pKingdom, null, "disaster", $"调粟{CnNum(pAmount)}自{pFromCity}于{pToCity}以赈乏");
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.ReliefGrain: " + e.Message); }
        }

        /// <summary>官道贯通（2026-12-17；2026-12-18 补人物）：同国两城修成官道 → 本纪/实录 + 全史 RoadBuilt + 督修者（太守/王）列传「事迹」。</summary>
        public static void RoadBuilt(Kingdom pKingdom, City pFromCity, City pToCity)
        {
            try
            {
                if (pKingdom == null || pFromCity == null || pToCity == null) return;
                string from = pFromCity.name ?? "?";
                string to = pToCity.name ?? "?";
                if (from.Length == 0 || to.Length == 0 || from == to) return;

                long pid; string pname;
                Actor a = PersonOf(pFromCity, pKingdom, out pid, out pname);
                string who = string.IsNullOrEmpty(pname) ? "" : ((LeaderOf(pFromCity) != null ? "太守" : "王") + pname);

                if (who.Length > 0)
                {
                    Log(pKingdom, "territory", $"遣{who}自{from}开道至{to}，以通商旅。");
                    RecordCountry(pKingdom, "RoadBuilt", $"{pKingdom.name}遣{who}自{from}开道至{to}，以通商旅。", null, pToCity);
                    if (a != null) RecordDeed(pid, pname, pKingdom, pFromCity, "road", $"督修自{from}至{to}官道，以通商旅");
                }
                else
                {
                    Log(pKingdom, "territory", $"自{from}开道至{to}，以通商旅。");
                    RecordCountry(pKingdom, "RoadBuilt", $"{pKingdom.name}自{from}开道至{to}，以通商旅。", null, pToCity);
                }
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.RoadBuilt: " + e.Message); }
        }

        /// <summary>被掠事实（劫掠掠走的无家可归者 → 本体 LineageLedger.RecordDisplacement → 列传「遭际」段）。</summary>
        public static void NoteDisplaced(long pActorId, string pActorName,
            long pFromKingdomId, string pFromKingdomName, long pToKingdomId, string pToKingdomName,
            string pFromCityName, string pToCityName)
        {
            try
            {
                if (!_ready) EnsureReady();
                if (_miRecordDisplacement == null) return;
                _miRecordDisplacement.Invoke(null, new object[]
                {
                    pActorId, pActorName ?? string.Empty,
                    pFromKingdomId, pFromKingdomName ?? string.Empty,
                    pToKingdomId, pToKingdomName ?? string.Empty,
                    pFromCityName ?? string.Empty, pToCityName ?? string.Empty
                });
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.NoteDisplaced: " + e.Message); }
        }

        // ═══════════ 人物事迹 / 引种 / 逃兵（2026-12-18）═══════════

        internal static void RecordDeed(long pActorId, string pActorName, Kingdom pKingdom, City pCity, string pKind, string pText)
        {
            try
            {
                if (pActorId < 0L || string.IsNullOrEmpty(pText)) return;
                EnsureReady();
                if (_miRecordDeed == null) return;
                long kid = pKingdom != null ? pKingdom.getID() : -1L;
                string kn = pKingdom != null ? (pKingdom.name ?? string.Empty) : string.Empty;
                string cn = pCity != null ? (pCity.name ?? string.Empty) : string.Empty;
                _miRecordDeed.Invoke(null, new object[] { pActorId, pActorName ?? string.Empty, kid, kn, cn, pKind ?? string.Empty, pText });
                DeedsRecorded++;
                if (_deedLogs < 60)
                {
                    _deedLogs++;
                    ExtLog.Info($"Ext1Chronicle: 事迹 [{pActorName}] {pText} → 列传");
                }
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.RecordDeed: " + e.Message); }
        }

        private static Actor LeaderOf(City pCity)
        {
            try { if (pCity != null && pCity.leader != null && pCity.leader.data != null) return pCity.leader; } catch { }
            return null;
        }

        private static Actor KingOf(Kingdom pKingdom)
        {
            try { if (pKingdom != null && pKingdom.king != null && pKingdom.king.data != null) return pKingdom.king; } catch { }
            return null;
        }

        /// <summary>某城主事者：优先太守，无则国王。</summary>
        private static Actor PersonOf(City pCity, Kingdom pKingdom, out long pId, out string pName)
        {
            Actor a = LeaderOf(pCity);
            if (a == null) a = KingOf(pKingdom);
            if (a != null)
            {
                pId = a.getID();
                pName = a.name ?? string.Empty;
                return a;
            }
            pId = -1L; pName = string.Empty; return null;
        }

        private static Actor PersonOf(Kingdom pKingdom, out long pId, out string pName)
        {
            Actor a = KingOf(pKingdom);
            if (a != null)
            {
                pId = a.getID();
                pName = a.name ?? string.Empty;
                return a;
            }
            pId = -1L; pName = string.Empty; return null;
        }

        /// <summary>引种（2026-12-18）：经济田首次种下新作物 → 本纪/实录 + 全史 CropIntroduced + 太守/王 列传「事迹」。</summary>
        public static void CropIntroduced(Kingdom pKingdom, City pCity, string pCropId, string pCropName)
        {
            try
            {
                if (pKingdom == null || pCity == null) return;
                string cn = pCity.name ?? "?";
                string crop = string.IsNullOrEmpty(pCropName) ? (string.IsNullOrEmpty(pCropId) ? "新作物" : pCropId) : pCropName;
                long pid; string pname;
                Actor a = PersonOf(pCity, pKingdom, out pid, out pname);
                bool isLeader = LeaderOf(pCity) != null;
                string who = string.IsNullOrEmpty(pname) ? "" : ((isLeader ? "太守" : "王") + pname);

                if (who.Length > 0)
                {
                    Log(pKingdom, "territory", $"{who}于{cn}引种{crop}。");
                    RecordCountry(pKingdom, "CropIntroduced", $"{pKingdom.name}{who}于{cn}引种{crop}。", null, pCity);
                }
                else
                {
                    Log(pKingdom, "territory", $"{cn}引种{crop}。");
                    RecordCountry(pKingdom, "CropIntroduced", $"{pKingdom.name}于{cn}引种{crop}。", null, pCity);
                }
                if (a != null) RecordDeed(pid, pname, pKingdom, pCity, "crop", $"于{cn}引种{crop}");
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.CropIntroduced: " + e.Message); }
        }

        /// <summary>军费不继、兵逃（2026-12-18）：本纪 war + 王 列传「事迹」。</summary>
        public static void WarDefect(Kingdom pKingdom, int pDefected)
        {
            try
            {
                if (pKingdom == null || pDefected <= 0) return;
                Log(pKingdom, "war", $"军费不继，兵逃{CnNum(pDefected)}人。");
                long pid; string pname;
                if (PersonOf(pKingdom, out pid, out pname) != null)
                    RecordDeed(pid, pname, pKingdom, null, "war", $"军费不继，战士逃散{CnNum(pDefected)}人");
            }
            catch (Exception e) { ExtLog.Debug("Ext1Chronicle.WarDefect: " + e.Message); }
        }

        // ═══════════ 数字（1–999 中文）═══════════

        private static string CnNum(int v)
        {
            if (v <= 0) return "零";
            string[] d = { "零", "一", "二", "三", "四", "五", "六", "七", "八", "九" };
            if (v < 10) return d[v];
            if (v < 20) return "十" + (v % 10 == 0 ? "" : d[v % 10]);
            if (v < 100) return d[v / 10] + "十" + (v % 10 == 0 ? "" : d[v % 10]);
            string h = d[v / 100] + "百";
            int r = v % 100;
            if (r == 0) return h;
            if (r < 10) return h + "零" + d[r];
            if (r < 20) return h + "一十" + (r % 10 == 0 ? "" : d[r % 10]);
            return h + d[r / 10] + "十" + (r % 10 == 0 ? "" : d[r % 10]);
        }

        public static void Reset()
        {
            Recorded = 0;
            FullRecorded = 0;
            DeedsRecorded = 0;
            _deedLogs = 0;
            _lastRaidChronYear.Clear();
        }
    }
}
