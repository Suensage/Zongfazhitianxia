using System;
using System.Reflection;
using HarmonyLib;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.Patches;
using ZongFaZhiExt.Cities;
using ZongFaZhiExt.Farms;

namespace ZongFaZhiExt
{
    /// <summary>
    /// 扩展模块入口（2026-12-16 与宗法制本体合并为单一模组「宗法制·天下」）。
    ///
    /// 由本体入口 Chinese_Name.ModClass.OnModLoad 调用 Install() 统一起装；
    /// 原先靠反射访问本体（ZfzBridge），合并后本体类型与本类同程序集，反射仍保留（ZfzBridge 已改为回退本程序集）。
    ///
    /// 功能挂载点（节选）：
    ///   需求1 地理大区称帝 → ImperialSystem.Eligible (postfix)
    ///   需求2 姓氏谱系界面 → ScrollWindow.clickShow 注入入口 + UiWindow 复刻风格窗口
    ///   需求3 人口统计修正 → LineageLedger.SafePopulation (postfix)
    /// </summary>
    public static class Ext1Bootstrap
    {
        private static Harmony _harmony;

        /// <summary>由本体 ModClass.OnModLoad 调用：安装全部扩展 Harmony 挂载与重置。</summary>
        public static void Install(Harmony pHarmony)
        {
            try
            {
                _harmony = pHarmony ?? new Harmony("ZongFaZhi.TianXia.Ext1");

                ExtLog.Info("==== 宗法制·天下 · 扩展模块 启动 ====");
                ExtLog.Info(ZfzBridge.Describe());

                if (!ZfzBridge.Available)
                {
                    ExtLog.Warn("未检测到宗法制本体类型（同程序集内应可见；异常），扩展功能不生效。");
                    return;
                }

                // 需求1：地理大区称帝
                SafeCall("需求1 大区称帝", delegate
                {
                    GeoRegionImperialPatch.Install(_harmony);
                });

                // 需求3：人口统计漏人修复
                SafeCall("需求3 人口修复", delegate
                {
                    PopulationFixPatch.Install(_harmony);
                });

                // 需求2：姓氏谱系入口与界面
                SafeCall("需求2 姓氏谱系", delegate
                {
                    SurnameTabPatch.Install();
                });

                // 需求4：地理大区查看（地图填色）
                SafeCall("需求4 天下大区", delegate
                {
                    GeoRegionMapPainter.Install(_harmony);
                });

                // 性能：帧耗时分布探针（渲染 vs 模拟占比 → 决定快进要不要跳过渲染）
                SafeCall("性能渲染探针", delegate
                {
                    ZongFaZhiExt.Core.PerfRenderProbe.Install(_harmony);
                });

                // 死国关系守卫（2026-12-16）：原版 DiplomacyRelation.recalculate 对已灭亡国家报 NRE
                SafeCall("死国关系守卫", delegate
                {
                    ZongFaZhiExt.States.DeadKingdomGuard.Install(_harmony);
                });

                // 射物守卫（2026-12-16 晚）：原版 Projectile.start 收到 null 射物 id → 崩 + NRE 洪流
                SafeCall("射物守卫", delegate
                {
                    ZongFaZhiExt.Patches.ProjectileGuard.Install(_harmony);
                });


                // 需求5：帝制降级到大区（每区一位皇帝）
                SafeCall("多帝系统", delegate
                {
                    MultiEmperorSystem.Install(_harmony);
                });

                // 需求5-B：失鼎与正统之战也降到大区尺度
                SafeCall("帝制尺度", delegate
                {
                    ImperialScalePatch.Install(_harmony);
                });

                // 需求5-C：胜者称帝判定 + 史官简报进度
                SafeCall("帝制尺度2", delegate
                {
                    ImperialScalePatch2.Install(_harmony);
                });

                // 需求2：城市三档制 + 忠诚度因素改写
                SafeCall("城市三档", delegate
                {
                    CityTierSystem.Install(_harmony);
                });

                // 需求2：按档位调整调兵
                SafeCall("调兵", delegate
                {
                    CityArmySystem.Install(_harmony);
                });

                // 需求2：按档位概率反叛
                SafeCall("概率反叛", delegate
                {
                    CityRebellionSystem.Install(_harmony);
                });

                // 需求11：都尉叛乱
                SafeCall("都尉叛乱", delegate
                {
                    MilitaryOfficerRebellion.Install(_harmony);
                });

                // 需求10：叛乱的三/四个判定时机
                SafeCall("叛乱时机", delegate
                {
                    CityRebellionTriggers.Install(_harmony);
                });

                // 需求8：宣战大区限制（非皇帝只能打本区/邻区）
                SafeCall("宣战限制", delegate
                {
                    WarRegionRestriction.Install(_harmony);
                });

                // 需求7：军队跟随行军（减少远距行军寻路）
                SafeCall("军队跟随", delegate
                {
                    ZongFaZhiExt.Armies.ArmyFollowSystem.Install(_harmony);
                });

                // 2026-12-21：旁路军（一城多军）—— 招安的功能底座，先把旁路走通
                SafeCall("旁路军", delegate
                {
                    ZongFaZhiExt.Armies.AuxArmySystem.Install(_harmony);
                });

                // 2026-12-22：中央军（仅农耕国；直属于国家的常备军，复用旁路）
                SafeCall("中央军", delegate
                {
                    ZongFaZhiExt.Armies.CentralArmySystem.Install(_harmony);
                });

                // 需求9：忠诚度提示框显示自定义构成
                SafeCall("忠诚度提示", delegate
                {
                    CityLoyaltyTooltipPatch.Install(_harmony);
                });

                // 需求2：城市详情显示档位
                SafeCall("城市档位UI", delegate
                {
                    CityTierStatRows.Install(_harmony);
                });


                // 需求15：国家种类（第一批 A1–A4）—— 数据/判定/手动入口
                SafeCall("国家种类", delegate
                {
                    ZongFaZhiExt.States.StateKindSystem.Reset();
                    ZongFaZhiExt.States.NomadEconomy.Reset();
                    ZongFaZhiExt.States.NomadSystem.Reset();
                    ZongFaZhiExt.States.NomadWarriorPatch.Install(_harmony);
                    ZongFaZhiExt.States.LivestockSystem.Reset();
                    ZongFaZhiExt.States.LivestockPatch.Install(_harmony);
                    ZongFaZhiExt.States.OpinionSystem.Reset();
                    ZongFaZhiExt.States.OpinionPatch.Install(_harmony);
                    ZongFaZhiExt.States.RaidSystem.Reset();
                    ZongFaZhiExt.States.RaidPatch.Install(_harmony);
                    ZongFaZhiExt.States.RaidBrush.Reset();
                    ZongFaZhiExt.States.BanditSystem.Reset();
                    ZongFaZhiExt.States.BanditSystem.Install(_harmony);
                    ZongFaZhiExt.States.FastForward.Reset();
                    ZongFaZhiExt.States.AllianceStability.Reset();
                    ZongFaZhiExt.States.PlotAllianceGuard.Install(_harmony);
                    ZongFaZhiExt.States.DeadKingdomGuard.Reset();
                    ZongFaZhiExt.Patches.ProjectileGuard.Reset();
                });

                // 需求19：经济系统（商品/价格/目标储备/繁荣度/同国调拨/市场买卖）
                SafeCall("经济系统", delegate
                {
                    ZongFaZhiExt.Economy.EconomySystem.Reset();
                    ZongFaZhiExt.Economy.ProductionSystem.Reset();
                    ZongFaZhiExt.Economy.ProductionSystem.Install(_harmony);
                    ZongFaZhiExt.Economy.FiscalContinuitySystem.Install(_harmony);
                });

                // 需求20：商业城市 / 商业国家（希腊城邦式）
                SafeCall("商业城市", delegate
                {
                    ZongFaZhiExt.Cities.CommercialCitySystem.Reset();
                    ZongFaZhiExt.Cities.CommercialCitySystem.Install(_harmony);
                    ZongFaZhiExt.States.CommercialStateSystem.Reset();
                    ZongFaZhiExt.States.CommercialStateSystem.Install(_harmony);
                });

                // 需求21：商业国的殖民地体系
                SafeCall("殖民地", delegate
                {
                    ZongFaZhiExt.States.ColonySystem.Reset();
                    ZongFaZhiExt.States.ColonySystem.Install(_harmony);
                });

                // 异常城主 / 造船 / 营建 防护（2026-12-18：223 年 NRE 风暴后补；城主资产不合格 → 撤换/跳过，不再刷 NRE）
                SafeCall("异常城主守卫", delegate
                {
                    ZongFaZhiExt.Cities.LeaderGuardSystem.Reset();
                    ZongFaZhiExt.Cities.LeaderGuardSystem.Install(_harmony);
                });

                // 需求22：据点（新城市大类）
                SafeCall("据点", delegate
                {
                    ZongFaZhiExt.Cities.StrongholdSystem.Reset();
                    ZongFaZhiExt.Cities.StrongholdSystem.Install(_harmony);
                });

                // 官道网络（2026-12-17）：同国城际官道 + 路网保护 + 修路工 2 名/城 + 官道入史
                SafeCall("官道网络", delegate
                {
                    ZongFaZhiExt.States.RoadNetworkSystem.Reset();
                    ZongFaZhiExt.States.RoadNetworkSystem.Install(_harmony);
                });

                // 需求22 追加：王国扩张加速（决策冷却 60→40 秒；据点不堵扩张 / 不作扩张源）
                SafeCall("王国扩张", delegate
                {
                    ZongFaZhiExt.Cities.ExpansionSystem.Reset();
                    ZongFaZhiExt.Cities.ExpansionSystem.Install(_harmony);
                });

                // 需求23：金钱外交与战争财政（赔款/求和/盟友援助/赠礼/军费）
                SafeCall("金钱外交", delegate
                {
                    ZongFaZhiExt.States.WarAmbitionSystem.Reset();
                    ZongFaZhiExt.States.MoneyDiplomacySystem.Reset();
                    ZongFaZhiExt.States.MoneyDiplomacySystem.Install(_harmony);
                });

                // 和谈与战果（2026-12-18；P0-1/2/3：借外交大修 PeaceTalks —— 战果分→期望→四档条约；战争窗口显示；赔款一次性%）
                SafeCall("和谈与战果", delegate
                {
                    ZongFaZhiExt.States.PeaceTalksSystem.Reset();
                    ZongFaZhiExt.States.PeaceTalksSystem.Install(_harmony);
                    ZongFaZhiExt.States.GrudgeSystem.Reset();
                    ZongFaZhiExt.Core.SafetyGuard.Reset();
                });

                // 2026-12-24：温和周期瘟疫（接管原版 plague 即时传播/伤害；随年份 Tick）
                SafeCall("周期瘟疫", delegate
                {
                    ZongFaZhiExt.States.EpidemicSystem.Reset();
                    ZongFaZhiExt.States.EpidemicSystem.Install(_harmony);
                });

                // 2026-12-18 二期：建筑/道路维护（粮抵≤90% → 城金 → 国库 → 失修/拆路；Building.isUsable postfix）
                SafeCall("建筑与道路维护", delegate
                {
                    ZongFaZhiExt.States.MaintenanceSystem.Reset();
                    ZongFaZhiExt.States.MaintenanceSystem.Install(_harmony);
                });

                // 金矿一城上限 1 → 2（2026-12-18；City.getLimitOfBuildingsType postfix）
                SafeCall("金矿上限", delegate
                {
                    ZongFaZhiExt.Cities.GoldMineCapSystem.Install(_harmony);
                });

                // 2026-12-24：城市消亡入本纪/实录（空城转中立 + 直接移除兜底）
                SafeCall("城市消亡入史", delegate
                {
                    ZongFaZhiExt.Chronicle.CityPerishedChronicle.Install(_harmony);
                });

                // 2026-12-18 报错修：残留建筑守卫（ChunkObjectContainer.addBuilding prefix：data==null 跳过 → 防 SimObjectsZones NRE）
                SafeCall("残留建筑守卫", delegate
                {
                    ZongFaZhiExt.Patches.StaleBuildingGuard.Install(_harmony);
                });

                // 需求14：无风车耕地（矩形农庄 + 生长减半）
                SafeCall("耕地改造", delegate
                {
                    FarmSystem.Install(_harmony);
                });

                // 需求13：史官简报刊天命页签 —— 多帝 + 大区口径 + 占比排名
                SafeCall("简报大区口径", delegate
                {
                    BriefingRegionScale.Install(_harmony);
                });

                // 需求6：史官简报大区筛选（数据过滤 + UI 按钮）
                SafeCall("简报大区筛选", delegate
                {
                    BriefingRegionFilter.Install(_harmony);
                    BriefingRegionFilterUi.Install(_harmony);
                });

                // 大区名牌：强制隐藏图标
                SafeCall("大区名牌", delegate
                {
                    GeoRegionNameplates.Install(_harmony);
                });

                // 兜底：驱动定期扫描（防止 showWindow 未触发）
                SafeCall("扫描驱动器", delegate
                {
                    InstallTickDriver(_harmony);
                });

                ExtLog.Info("==== 宗法制·天下 加载完成 ====");
                ExtLog.Info($"UiBridge 可用={UiBridge.IsAvailable}");
            }
            catch (Exception e)
            {
                ExtLog.Error("OnModLoad 异常: " + e);
            }
        }

        private static void SafeCall(string pName, Action pAction)
        {
            try
            {
                pAction();
            }
            catch (Exception e)
            {
                ExtLog.Warn(pName + " 挂载失败（其余功能继续）: " + e.Message);
            }
        }

        /// <summary>
        /// 用 Harmony 挂每帧执行的方法来驱动定期扫描。
        ///
        /// 注意：World 类**没有** Update 方法（曾因此导致驱动未启动）。
        /// 改用 CanvasMain.Update —— UI 主画布，每帧都跑，且按钮挂在它下面。
        /// </summary>
        private static void InstallTickDriver(Harmony pHarmony)
        {
            MethodInfo target = HarmonyLib.AccessTools.Method(typeof(CanvasMain), "Update");
            string name = "CanvasMain.Update";

            if (target == null)
            {
                target = HarmonyLib.AccessTools.Method(typeof(MapBox), "Update");
                name = "MapBox.Update";
            }

            if (target == null)
            {
                ExtLog.Warn("扫描驱动: 找不到可用的每帧钩子，底栏按钮不会创建");
                return;
            }

            pHarmony.Patch(target,
                postfix: new HarmonyLib.HarmonyMethod(typeof(Ext1Bootstrap), nameof(AfterWorldUpdate)));
            ExtLog.Info("扫描驱动: 已挂载 " + name);
        }

        private static void AfterWorldUpdate()
        {
            try
            {
                SurnameTabPatch.TickScan();
                GeoRegionImperialPatch.TickDiagnostic();
                GeoRegionMapPainter.Tick();
                ZongFaZhiExt.States.FastForward.Tick();
                ZongFaZhiExt.Armies.AuxArmySystem.Tick();
                ZongFaZhiExt.Armies.CentralArmySystem.Tick();
            }
            catch
            {
            }
        }

        public static void Reload()
        {
            try
            {
                GeoRegionImperialPatch.ResetCache();
                ZongFaZhiExt.States.RoadNetworkSystem.Reset();
                ExtLog.Info("已热重载。");
            }
            catch (Exception e)
            {
                ExtLog.Warn("Reload 异常: " + e.Message);
            }
        }
    }
}
