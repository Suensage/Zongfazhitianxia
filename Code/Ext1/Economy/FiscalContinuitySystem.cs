using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.Economy
{
    /// <summary>
    /// 2026-12-26 长局返修：财政信用与国储不随城亡/国绝蒸发。
    ///
    /// 城废（CityManager.removeObject 前）：
    ///   · 2026-12-26 折中修订：不再全额保全。城废时只按“当时真实存活居民 + 城内存量实物估值”打折清偿；
    ///     人已死光/城已空 → 居民与城账均不赔付；幸存者每人有极少基本保护，余下靠真实库存的30%变价池。
    ///     其余信用明确核销，接受一次性损失，避免全额救助带来通胀/道德风险。
    ///   · 受保护的城账分给同国其它城城账（用于接济移民公共开支）；居民分给同国其它城居民；
    ///     无同国城 → 他国城。找不到任何文明接收方才记无主损失；不改变原版废城/人口机制。
    /// 国绝（KingdomManager.removeObject 前）：
    ///   · 国库信用及全部37类真实国储，按人口分给其它现存文明王国；受领国之后灭亡会继续转给下一任。
    ///   · 野国/无数据不处理；结构保留原版处理。仅数据账，不产出实物资源。
    /// 只做财政结算和日志，不改城/国移除结果；用弱表防同对象重复处理。
    /// </summary>
    internal static class FiscalContinuitySystem
    {
        /// <summary>
        /// 2026-12-27实机：据点系统会先迁民/拆建筑再removeObject，届时账户已不再等于年度快照。
        /// 在它的清理入口最先调用同一份城市清偿逻辑；幂等，不改变据点迁移/拆除规则。
        /// </summary>
        public static void PreSettleCityBeforeExternalCleanup(City c)
        {
            try { BeforeCityRemove(c); }
            catch (Exception e) { Errors++; ExtLog.Warn("FiscalContinuity.PreSettleCityBeforeExternalCleanup异常: " + e); }
        }

        /// <summary>
        /// 2026-12-27：流寇解散/招安在拆城前直接调用。此时.removeObject尚未到，先把其国库及名下城账
        /// 按既有规则接管，避免bandit专用清理先动城/数据。幂等；业务清理随后照旧。
        /// </summary>
        public static void PreSettleBeforeExternalCleanup(Kingdom k)
        {
            try
            {
                if (k == null || k.data == null) return;
                BeforeKingdomRemove(k);
                var cs = World.world != null && World.world.cities != null ? World.world.cities.list : null;
                if (cs == null) return;
                var owned = new List<City>();
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c.data == null) continue;
                    Kingdom ck = null; try { ck = c.kingdom; } catch { ck = null; }
                    if (ReferenceEquals(ck, k)) owned.Add(c);
                }
                for (int i = 0; i < owned.Count; i++) BeforeCityRemove(owned[i]);
            }
            catch (Exception e) { Errors++; ExtLog.Warn("FiscalContinuity.PreSettleBeforeExternalCleanup异常: " + e); }
        }

        private static bool _installed;
        private static readonly ConditionalWeakTable<City, object> _cityDone = new ConditionalWeakTable<City, object>();
        private static readonly ConditionalWeakTable<Kingdom, object> _kingdomDone = new ConditionalWeakTable<Kingdom, object>();

        /// <summary>居民基本保护：每名在城废瞬间仍真实存活的居民最多保2信用；不是新增发行，只是不全额核销。</summary>
        public const int PersonalRescuePerLivingPerson = 2;
        /// <summary>实物变价池：按城内存量实物（有基准价的可入库物资）总值的30%作为清偿能力上限。</summary>
        public const int GoodsSalvagePercent = 30;
        // CityCreditMoved/CityHouseholdMoved = 实际保护并疏通的信用；WrittenOff = 按政策核销。
        public static int CitySettlements, CityCreditMoved, CityHouseholdMoved;
        public static int CityCreditWrittenOff, CityHouseholdWrittenOff;
        public static long CityLivingAtSettlement, CityGoodsBaseValueAtSettlement;
        public static int KingdomSettlements, KingdomCreditsMoved, KingdomReserveUnitsMoved, KingdomReserveBidMoved;
        public static int OrphanCreditsLost, OrphanReserveUnitsLost;
        public static int Errors;
        // 2026-12-26 验收诊断：实机91次国家终结却继承统计0，必须分清钩子未调用、被过滤、零资产还是异常。
        public static int KingdomRemoveCalls, KingdomRemoveSkipped, KingdomRemoveZeroAsset, KingdomRemoveDuplicate;
        public static int KingdomRemoveWildWithAsset, KingdomRemoveDuplicateWithAsset;
        // 城废进入/结果全漏斗：只记清偿成功会掩盖“根本没进钩子”的余额。进入即计数，Null/重复/无余额分开。
        public static int CityRemoveCalls, CityRemoveNullData, CityRemoveRepeated, CityRemoveZeroBalance, CityRemovePositive, CityRemoveFailed;
        public static int CityRemoveRepeatedWithAsset;

        public static void Reset()
        {
            CitySettlements = CityCreditMoved = CityHouseholdMoved = CityCreditWrittenOff = CityHouseholdWrittenOff = 0;
            CityLivingAtSettlement = CityGoodsBaseValueAtSettlement = 0;
            KingdomSettlements = KingdomCreditsMoved = KingdomReserveUnitsMoved = KingdomReserveBidMoved = 0;
            OrphanCreditsLost = OrphanReserveUnitsLost = Errors = 0;
            KingdomRemoveCalls = KingdomRemoveSkipped = KingdomRemoveZeroAsset = KingdomRemoveDuplicate = 0;
            KingdomRemoveWildWithAsset = KingdomRemoveDuplicateWithAsset = 0;
            CityRemoveCalls = CityRemoveNullData = CityRemoveRepeated = CityRemoveZeroBalance = CityRemovePositive = CityRemoveFailed = 0;
            CityRemoveRepeatedWithAsset = 0;
        }

        public static void Install(Harmony pHarmony)
        {
            if (_installed || pHarmony == null) return;
            _installed = true;
            try
            {
                MethodInfo cm = AccessTools.Method(typeof(CityManager), "removeObject", new[] { typeof(City) });
                if (cm != null)
                {
                    pHarmony.Patch(cm, prefix: new HarmonyMethod(typeof(FiscalContinuitySystem), nameof(BeforeCityRemove)));
                    ExtLog.Info("FiscalContinuity: 已挂 CityManager.removeObject（城废按真实存活人口/库存折价清偿，其余核销）");
                }
                else ExtLog.Warn("FiscalContinuity: 未找到 CityManager.removeObject");

                // 2026-12-27 实机：有余额城会先走 turnCityToNeutral（空城变野/废墟），不走 removeObject；
                // removeObject 钩子后来只看到零余额。转野前同一个清偿入口先结算，_cityDone防重复。
                MethodInfo neutral = AccessTools.Method(typeof(City), "turnCityToNeutral", Type.EmptyTypes);
                if (neutral != null)
                {
                    pHarmony.Patch(neutral, prefix: new HarmonyMethod(typeof(FiscalContinuitySystem), nameof(BeforeCityRemove)));
                    ExtLog.Info("FiscalContinuity: 已挂 City.turnCityToNeutral（空城变野前先清偿账本，防数据随后清除）");
                }
                else ExtLog.Warn("FiscalContinuity: 未找到 City.turnCityToNeutral");
            }
        catch (Exception e) { Errors++; ExtLog.Warn("FiscalContinuity: 城市疏散挂载失败 " + e.Message); }

        try
        {
            // 最后一座城易主前先接管旧国国库/国储；等原版removeObject时自定义data已被清成0。
            MethodInfo sk = AccessTools.Method(typeof(City), "setKingdom", new[] { typeof(Kingdom), typeof(bool) });
            if (sk != null)
            {
                pHarmony.Patch(sk, prefix: new HarmonyMethod(typeof(FiscalContinuitySystem), nameof(BeforeCityTransfer)));
                ExtLog.Info("FiscalContinuity: 已挂 City.setKingdom（旧国最后城市易主前先结算国库，防无声清零）");
            }
            else ExtLog.Warn("FiscalContinuity: 未找到 City.setKingdom，最后城市防漏结算未挂");
        }
        catch (Exception e) { Errors++; ExtLog.Warn("FiscalContinuity: 最后城市防漏结算挂载失败 " + e.Message); }

            try
            {
                MethodInfo km = AccessTools.Method(typeof(KingdomManager), "removeObject", new[] { typeof(Kingdom) });
                if (km != null)
                {
                    pHarmony.Patch(km, prefix: new HarmonyMethod(typeof(FiscalContinuitySystem), nameof(BeforeKingdomRemove)));
                    ExtLog.Info("FiscalContinuity: 已挂 KingdomManager.removeObject（国绝继承国库信用/全部实物储备）");
                }
                else ExtLog.Warn("FiscalContinuity: 未找到 KingdomManager.removeObject");

                // 2026-12-27 19:13实机：无城无众的流寇被原版checkDeadObjects自动回收，
                // removeObject钩子确实调用但已成零资产（12/8国库无凭证消失）。在“判定可移除”时先接管。
                MethodInfo ready = AccessTools.Method(typeof(Kingdom), "isReadyForRemoval", Type.EmptyTypes);
                if (ready != null)
                {
                    pHarmony.Patch(ready, postfix: new HarmonyMethod(typeof(FiscalContinuitySystem), nameof(AfterKingdomReadyForRemoval)));
                    ExtLog.Info("FiscalContinuity: 已挂 Kingdom.isReadyForRemoval（原版自动回收无城流寇前先接管国库）");
                }
                else ExtLog.Warn("FiscalContinuity: 未找到 Kingdom.isReadyForRemoval");
            }
            catch (Exception e) { Errors++; ExtLog.Warn("FiscalContinuity: 国库继承挂载失败 " + e.Message); }
        }

        private static bool IsLivingCity(City pCity)
        {
            if (pCity == null || pCity.data == null) return false;
            Kingdom k = null; try { k = pCity.kingdom; } catch { k = null; }
            if (k == null || k.data == null) return false;
            bool wild = true; try { wild = k.wild; } catch { wild = true; }
            return !wild;
        }

        private static List<City> FindCityRecipients(City pCity, Kingdom pOldKingdom)
        {
            List<City> same = new List<City>();
            List<City> any = new List<City>();
            try
            {
                var cs = World.world.cities.list;
                if (cs == null) return same;
            for (int i = 0; i < cs.Count; i++)
            {
                City c = cs[i];
                if (ReferenceEquals(c, pCity) || !IsLivingCity(c)) continue;
                if (_cityDone.TryGetValue(c, out _)) continue; // 已清偿、只等原版释放的对象不能再收钱
                Kingdom ck = null; try { ck = c.kingdom; } catch { ck = null; }
                if (ck != null && _kingdomDone.TryGetValue(ck, out _)) continue; // 同批将亡国的兄弟城也不能当保险箱
                // 不把被拆城的钱又发给同一座正被拆的城；只选原王国之外的其它活城。
                if (pOldKingdom != null && pOldKingdom.data != null)
                {
                    if (ReferenceEquals(ck, pOldKingdom)) same.Add(c);
                }
                    any.Add(c);
                }
            }
            catch (Exception e) { Errors++; ExtLog.Debug("FiscalContinuity.FindCityRecipients: " + e.Message); }
            return same.Count > 0 ? same : any;
        }

        /// <summary>真实存活：此刻仍属于该城且isAlive的单位；读取失败才退回原版人口计数。</summary>
        private static int CountLivingResidents(City pCity)
        {
            int live = 0; bool scanned = false;
            try
            {
                foreach (Actor a in World.world.units)
                {
                    if (a == null || a.data == null) continue;
                    if (!ReferenceEquals(a.city, pCity)) continue;
                    bool alive = false; try { alive = a.isAlive(); } catch { alive = false; }
                    if (alive) live++;
                }
                scanned = true;
            }
            catch { scanned = false; }
            if (scanned) return live;
            try { int p = pCity.getPopulationPeople(); return p > 0 ? p : 0; } catch { return 0; }
        }

        /// <summary>城废前仍在城库存的真实实物基准总值（只计有基准价的可入库物资，不含土地建筑工具）。</summary>
        private static long CityStockBaseValue(City pCity)
        {
            long value = 0;
            try
            {
                string[] goods = EconomySystem.Commodities;
                for (int i = 0; i < goods.Length; i++)
                {
                    string rid = goods[i];
                    if (string.IsNullOrEmpty(rid)) continue;
                    int price = 0; try { price = EconomySystem.BasePriceOf(rid); } catch { price = 0; }
                    if (price <= 0) continue;
                    int a = 0; try { a = pCity.getResourcesAmount(rid); } catch { a = 0; }
                    if (a > 0) value += (long)a * price;
                }
                int gp = 0; try { gp = EconomySystem.BasePriceOf(EconomySystem.R_Gold); } catch { gp = 0; }
                int ga = 0; try { ga = pCity.getResourcesAmount(EconomySystem.R_Gold); } catch { ga = 0; }
                if (ga > 0 && gp > 0) value += (long)ga * gp;
            }
            catch { }
            return value > 0 ? value : 0;
        }

        /// <summary>
        /// 城废折中清偿策略（纯整数、可复算）：
        ///   可保护池 = 活人×2 + floor(真实库存基准值×30%)；无活人则0（人没了不全额保全）。
        ///   先保居民（先占每人2的基本保护，再用实物变价池补），居民用剩的实物池才可用于城账。
        ///   保护额只是原账户里的信用不全额核销，不新发；未获保护的原余额由城销毁一并核销。
        /// </summary>
        private static void CityRescueAmounts(int pCityCredit, int pHousehold, int pLiving, long pGoodsBaseValue,
            out int pHouseholdProtected, out int pCityProtected)
        {
            pHouseholdProtected = 0; pCityProtected = 0;
            if (pLiving <= 0 || (pCityCredit <= 0 && pHousehold <= 0)) return;
            long goodsPool = pGoodsBaseValue > 0 ? pGoodsBaseValue * GoodsSalvagePercent / 100 : 0;
            long basic = (long)pLiving * PersonalRescuePerLivingPerson;
            long hhCapLong = basic + goodsPool;
            long hhProt = Math.Min((long)Math.Max(0, pHousehold), hhCapLong);
            pHouseholdProtected = hhProt > int.MaxValue ? int.MaxValue : (int)hhProt;
            long goodsUsedByHH = Math.Max(0, hhProt - basic);
            long cityGoodsPool = Math.Max(0, goodsPool - goodsUsedByHH);
            long cityProt = Math.Min((long)Math.Max(0, pCityCredit), cityGoodsPool);
            pCityProtected = cityProt > int.MaxValue ? int.MaxValue : (int)cityProt;
        }

        /// <summary>
        /// City.setKingdom prefix：若这是旧国最后一座城且要换主，先在旧国尚可读时结算其国库/国储。
        /// 2026-12-27 实机：14个消失王国的国库1085在removeObject入口已是0，事后钩子无法追回。
        /// 仅正常运行易主（非读档），且幂等由_kingdomDone和余额读取保护。
        /// </summary>
        private static void BeforeCityTransfer(City __instance, Kingdom pKingdom, bool pFromLoad)
        {
            try
            {
                if (pFromLoad || __instance == null || __instance.data == null) return;
                Kingdom old = null; try { old = __instance.kingdom; } catch { old = null; }
                if (old == null || old.data == null || ReferenceEquals(old, pKingdom)) return;
                var cs = World.world != null && World.world.cities != null ? World.world.cities.list : null;
                if (cs == null) return;
                int owners = 0;
                for (int i = 0; i < cs.Count; i++)
                {
                    City c = cs[i];
                    if (c == null || c.data == null) continue;
                    Kingdom ck = null; try { ck = c.kingdom; } catch { ck = null; }
                    if (ReferenceEquals(ck, old)) owners++;
                }
                if (owners > 1) return;
                BeforeKingdomRemove(old);
            }
            catch (Exception e)
            {
                Errors++;
                ExtLog.Warn("FiscalContinuity.BeforeCityTransfer异常: " + e);
            }
        }

        /// <summary>CityManager.removeObject / City.turnCityToNeutral prefix：在原版释放城data前，按真实人口/库存折价清偿、其余核销。</summary>
        private static void BeforeCityRemove(City __instance)
        {
            try
            {
                City c = __instance;
                CityRemoveCalls++;
                if (c == null || c.data == null) { CityRemoveNullData++; return; }
                int cc = FiscalCreditSystem.GetCityCredit(c);
                int hh = FiscalCreditSystem.GetHousehold(c);
                if (_cityDone.TryGetValue(c, out _))
                {
                    if (cc <= 0 && hh <= 0) { CityRemoveRepeated++; return; }
                    // 与王国旧对象再现资产同理：旧钩子曾见过零余额后此城又得收入，不能按重复吞掉。
                    CityRemoveRepeatedWithAsset++;
                    _cityDone.Remove(c);
                    ExtLog.Warn($"FiscalContinuity: [{(c.name ?? "?")}] 旧城再现余额（居民{hh}/城账{cc}），重新清偿");
                }
                if (cc <= 0 && hh <= 0) { CityRemoveZeroBalance++; _cityDone.Add(c, new object()); return; }
                CityRemovePositive++;

                int live = CountLivingResidents(c);
                long goodsValue = CityStockBaseValue(c);
                int protectHH, protectCity;
                CityRescueAmounts(cc, hh, live, goodsValue, out protectHH, out protectCity);
                int writeHH = hh - protectHH; if (writeHH < 0) writeHH = 0;
                int writeCity = cc - protectCity; if (writeCity < 0) writeCity = 0;
                CityLivingAtSettlement += live;
                CityGoodsBaseValueAtSettlement += goodsValue;

                Kingdom old = null; try { old = c.kingdom; } catch { old = null; }
                List<City> recipients = FindCityRecipients(c, old);
            if (recipients.Count == 0)
            {
                // 即使按政策应保护，也无现存文明可接。未保护部分是政策核销；保护部分记无主损失。
                // 2026-12-27 长程实机：无接收方分支只加统计、没实际Take，原版随后清data→审计出现无凭证缺口。
                // 先真实扣除入低层流出，再让原版移除；保护/核销仍分别记无主与政策核销，不新发。
                if (cc > 0) FiscalCreditSystem.TakeCityCredit(c, cc, 0);
                if (hh > 0) FiscalCreditSystem.TakeHousehold(c, hh);
                CityHouseholdWrittenOff += writeHH;
                CityCreditWrittenOff += writeCity;
                    OrphanCreditsLost += protectHH + protectCity;
                    CitySettlements++;
                    _cityDone.Add(c, new object());
                    ExtLog.Warn($"FiscalContinuity: [{(c.name ?? "?")}] 城废无现存文明：活人 {live}/库存基准值 {goodsValue}，应保护 居民 {protectHH}+城账 {protectCity} 无主，核销 居民 {writeHH}+城账 {writeCity}");
                    return;
                }

                int takenCity = cc > 0 ? FiscalCreditSystem.TakeCityCredit(c, cc, 0) : 0;
                int takenHH = hh > 0 ? FiscalCreditSystem.TakeHousehold(c, hh) : 0;
                int gotCity = FiscalCreditSystem.DistributeCityCredits(recipients, protectCity);
                int gotHH = FiscalCreditSystem.DistributeHouseholds(recipients, protectHH);
                if (gotCity > protectCity) gotCity = protectCity;
                if (gotHH > protectHH) gotHH = protectHH;
                // 只对“政策应保护”的金额兜底；不允许尾数分配把已核销的部分又发出去。
                if (protectHH > gotHH) { FiscalCreditSystem.AddHousehold(recipients[0], protectHH - gotHH); gotHH = protectHH; }
                if (protectCity > gotCity) { FiscalCreditSystem.AddCityCredit(recipients[0], protectCity - gotCity); gotCity = protectCity; }

                CityCreditMoved += gotCity;
                CityHouseholdMoved += gotHH;
                CityHouseholdWrittenOff += Math.Max(0, hh - gotHH);
                CityCreditWrittenOff += Math.Max(0, cc - gotCity);
                CitySettlements++;
                ExtLog.Info($"FiscalContinuity: [{(c.name ?? "?")}] 城废折价清偿：当时活人 {live}、库存基准值 {goodsValue} → 保护疏散 城账 {gotCity}+居民 {gotHH}；核销 城账 {cc - gotCity}+居民 {hh - gotHH}（不再全额保全） → {recipients.Count} 座现存城");
                _cityDone.Add(c, new object());
            }
            catch (Exception e)
            {
                Errors++;
                CityRemoveFailed++;
                ExtLog.Warn("FiscalContinuity.BeforeCityRemove异常: " + e);
            }
        }

        private static bool IsLivingCivilized(Kingdom k)
        {
            if (k == null || k.data == null) return false;
            bool wild = true; try { wild = k.wild; } catch { wild = true; }
            if (wild) return false;
            bool civ = false; try { civ = k.isCiv(); } catch { civ = false; }
            return civ;
        }

        private static long KingdomWeight(Kingdom k)
        {
            int pop = 0; try { pop = k.getPopulationPeople(); } catch { pop = 0; }
            if (pop > 0) return pop;
            int cities = 0; try { cities = k.countCities(); } catch { cities = 0; }
            return cities > 0 ? cities : 1;
        }

        private static List<Kingdom> FindKingdomRecipients(Kingdom pOld)
        {
            List<Kingdom> list = new List<Kingdom>();
            try
            {
                var ks = World.world.kingdoms.list;
                if (ks == null) return list;
                for (int i = 0; i < ks.Count; i++)
                {
                    Kingdom k = ks[i];
                    if (ReferenceEquals(k, pOld) || !IsLivingCivilized(k)) continue;
                    list.Add(k);
                }
            }
            catch (Exception e) { Errors++; ExtLog.Debug("FiscalContinuity.FindKingdomRecipients: " + e.Message); }
            return list;
        }

        private static int DistributeTreasury(List<Kingdom> pRecipients, int pAmount)
        {
            if (pRecipients == null || pRecipients.Count == 0 || pAmount <= 0) return 0;
            int n = pRecipients.Count;
            long totalW = 0;
            long[] weights = new long[n];
            for (int i = 0; i < n; i++) { weights[i] = KingdomWeight(pRecipients[i]); totalW += weights[i]; }
            if (totalW <= 0) { for (int i = 0; i < n; i++) weights[i] = 1; totalW = n; }
            int last = 0;
            for (int i = 0; i < n; i++) if (weights[i] > 0) last = i;
            int left = pAmount, moved = 0;
            for (int i = 0; i <= last && left > 0; i++)
            {
                if (weights[i] <= 0) continue;
                int share = (i == last) ? left : (int)((long)pAmount * weights[i] / totalW);
                if (share <= 0) continue;
                if (share > left) share = left;
                EconomySystem.AddTreasury(pRecipients[i], share);
                moved += share; left -= share;
            }
            return moved;
        }

        private static int DistributeReserve(List<Kingdom> pRecipients, string pResource, int pAmount, out int pBidValue)
        {
            pBidValue = 0;
            if (pRecipients == null || pRecipients.Count == 0 || pAmount <= 0) return 0;
            int n = pRecipients.Count;
            long totalW = 0;
            long[] weights = new long[n];
            for (int i = 0; i < n; i++) { weights[i] = KingdomWeight(pRecipients[i]); totalW += weights[i]; }
            if (totalW <= 0) { for (int i = 0; i < n; i++) weights[i] = 1; totalW = n; }
            int last = 0;
            for (int i = 0; i < n; i++) if (weights[i] > 0) last = i;
            int left = pAmount, moved = 0;
            for (int i = 0; i <= last && left > 0; i++)
            {
                if (weights[i] <= 0) continue;
                int share = (i == last) ? left : (int)((long)pAmount * weights[i] / totalW);
                if (share <= 0) continue;
                if (share > left) share = left;
                FiscalCreditSystem.AddReserve(pRecipients[i], pResource, share);
                moved += share; left -= share;
            }
            int price = 0; try { price = EconomySystem.BasePriceOf(pResource); } catch { price = 0; }
            double bidRate = pResource == EconomySystem.R_Gold ? 1.0 : (double)FiscalCreditSystem.NonGoldTenderRate;
            pBidValue = (int)Math.Round(moved * (double)price * bidRate);
            return moved;
        }

        /// <summary>KingdomManager.removeObject prefix：尽量在原版makeSurvivorsToNomads/释放data前把国库与全部实物储备转交。</summary>
        /// <summary>isReadyForRemoval postfix：只有返回true（原版下一步会排队自动回收）才提前结算。</summary>
        private static void AfterKingdomReadyForRemoval(Kingdom __instance, bool __result)
        {
            try
            {
                if (!__result || __instance == null) return;
                BeforeKingdomRemove(__instance);
            }
            catch (Exception e)
            {
                Errors++;
                ExtLog.Warn("FiscalContinuity.AfterKingdomReadyForRemoval异常: " + e);
            }
        }

        private static void BeforeKingdomRemove(Kingdom __instance)
        {
            try
            {
                Kingdom k = __instance;
                KingdomRemoveCalls++;
                if (k == null) { KingdomRemoveSkipped++; return; }
                bool wild = true;
                try { wild = k.wild; } catch { wild = true; }
                // 2026-12-26 诊断版实机：78次removeObject全部 wild=False,civ=False,data=True。
                // 原版在进入removeObject前已把将亡王国的asset/名字清成废墟态，isCiv()不再可用；
                // 若还要求isCiv，会把真正文明国绝全部滤掉。这里只排除野国和无data，保留原版即将释放的国库数据。
                if (k.data == null)
                {
                    KingdomRemoveSkipped++;
                    if (KingdomRemoveSkipped <= 8)
                    {
                        // 2026-12-26 实机：原版销毁野国时name也可能抛NRE，诊断日志不能反过来污染继承Errors。
                        try
                        {
                            string skipName = "?";
                            try { skipName = k.name ?? "?"; } catch { skipName = "?"; }
                            ExtLog.Info($"FiscalContinuity: 国绝继承跳过 [{skipName}] wild={wild}, data={(k.data != null)}（仅野国或无数据应跳过）");
                        }
                        catch { }
                    }
                    return;
                }
                int tr = 0; try { tr = EconomySystem.GetTreasury(k); } catch { tr = 0; }
                List<KeyValuePair<string, int>> reserves = new List<KeyValuePair<string, int>>();
                string[] goods = EconomySystem.Commodities;
                for (int i = 0; i < goods.Length; i++)
                {
                    string rid = goods[i];
                    if (string.IsNullOrEmpty(rid) || rid == EconomySystem.R_Gold) continue;
                    int a = FiscalCreditSystem.GetReserve(k, rid);
                    if (a > 0) reserves.Add(new KeyValuePair<string, int>(rid, a));
                }
                int goldAmt = FiscalCreditSystem.GetReserve(k, EconomySystem.R_Gold);
                if (goldAmt > 0) reserves.Add(new KeyValuePair<string, int>(EconomySystem.R_Gold, goldAmt));
                bool already = _kingdomDone.TryGetValue(k, out _);
                if (tr <= 0 && reserves.Count == 0)
                {
                    try
                    {
                        int zeroAssetYear = 0;
                        try { zeroAssetYear = Date.getCurrentYear(); } catch { }
                        ZongFaZhiExt.Economy.FiscalArrearsLedger.NoteKingdomRemoved(
                            k, SafeKingdomName(k), zeroAssetYear, false, 0);
                    }
                    catch { }
                    // 零资产不记done：旧版在这里记done后，若同一对象又获税入再被移除，会被当重复调用而漏掉。
                    if (already) KingdomRemoveDuplicate++; else KingdomRemoveZeroAsset++;
                    return;
                }
                // 实机147年验收：被wild过滤/被done判重复的调用里仍有非零国库，随后总账真实减少。
                // 有资产就必须处理：野国不再跳过；旧对象再现资产则重新打开一次性标记再继承。
                if (already)
                {
                    KingdomRemoveDuplicateWithAsset++;
                    _kingdomDone.Remove(k);
                    ExtLog.Warn($"FiscalContinuity: [{SafeKingdomName(k)}] 旧对象再现资产（国库{tr}/储备{reserves.Count}类），不按重复跳过，重新接管");
                }
                if (wild) KingdomRemoveWildWithAsset++;

                List<Kingdom> recipients = FindKingdomRecipients(k);
                try
                {
                    int arrearsEndYear = 0;
                    try { arrearsEndYear = Date.getCurrentYear(); } catch { }
                    // Assets are inherited, but this ledger intentionally has no liability recipient.
                    // Preserve that fact as a historical debt-extinction entry (no economics mutation).
                    ZongFaZhiExt.Economy.FiscalArrearsLedger.NoteKingdomRemoved(
                        k, SafeKingdomName(k), arrearsEndYear, true, recipients.Count);
                }
                catch { }
                if (recipients.Count == 0)
            {
                // 同上：无现存文明接续也必须真实TakeTreasury留下低层核销流水，不能只记OrphanCreditsLost。
                if (tr > 0) EconomySystem.TakeTreasury(k, tr);
                OrphanCreditsLost += tr;
                    for (int i = 0; i < reserves.Count; i++) OrphanReserveUnitsLost += reserves[i].Value;
                    _kingdomDone.Add(k, new object());
                    ExtLog.Warn($"FiscalContinuity: [{SafeKingdomName(k)}] 国绝无其它现存文明可继承，信用 {tr}、国储类别 {reserves.Count} 无主");
                    return;
                }
                int got = tr > 0 ? EconomySystem.TakeTreasury(k, tr) : 0;
                int movedTreasury = got > 0 ? DistributeTreasury(recipients, got) : 0;
                if (got > movedTreasury) { EconomySystem.AddTreasury(recipients[0], got - movedTreasury); movedTreasury = got; }
                int units = 0, bid = 0;
                for (int i = 0; i < reserves.Count; i++)
                {
                    int gotRes = FiscalCreditSystem.TakeReserve(k, reserves[i].Key);
                    if (gotRes <= 0) continue;
                    int pv; int gotMoved = DistributeReserve(recipients, reserves[i].Key, gotRes, out pv);
                    if (gotMoved < gotRes)
                    {
                        int left = gotRes - gotMoved;
                        FiscalCreditSystem.AddReserve(recipients[0], reserves[i].Key, left);
                        int price = 0; try { price = EconomySystem.BasePriceOf(reserves[i].Key); } catch { price = 0; }
                        double rate = reserves[i].Key == EconomySystem.R_Gold ? 1.0 : (double)FiscalCreditSystem.NonGoldTenderRate;
                        pv += (int)Math.Round(left * (double)price * rate);
                        gotMoved = gotRes;
                    }
                    units += gotMoved; bid += pv;
                }
                KingdomCreditsMoved += movedTreasury;
                KingdomReserveUnitsMoved += units;
                KingdomReserveBidMoved += bid;
                if (movedTreasury + units > 0)
                {
                    KingdomSettlements++;
                    ExtLog.Info($"FiscalContinuity: [{SafeKingdomName(k)}] 国绝继承 国库信用 {movedTreasury}+实物 {units} 件/约 {bid} 信用等价 → {recipients.Count} 个现存文明按人口分继（不再蒸发）");
                }
                _kingdomDone.Add(k, new object());
            }
            catch (Exception e)
            {
                Errors++;
                ExtLog.Warn("FiscalContinuity.BeforeKingdomRemove异常: " + e);
            }
        }

        /// <summary>原版removeObject时野国的name getter也可能NRE；仅诊断用，不能影响继承/异常计数。</summary>
        private static string SafeKingdomName(Kingdom k)
        {
            try { return k?.name ?? "?"; } catch { return "?"; }
        }
    }
}
