using System;
using System.Reflection;
using Chinese_Name.ui;
using Chinese_Name.ui.kit;
using HarmonyLib;

namespace Chinese_Name
{
    /// <summary>
    /// 城市详情：牲畜数量行（扩展模块 畜牧系统）。
    ///
    /// 数据键 ext1_livestock_city 由扩展模块 写入 actor 数据；
    /// 这里只读统计，不依赖扩展模块 的类型（扩展模块 没装时显示 0）。
    /// </summary>
    public sealed class CityLivestockPatch : IPatch
    {
        private static bool _initialized;
        private static MethodInfo _showStat;

        public void Initialize()
        {
            if (_initialized) return;

            try
            {
                Harmony harmony = new Harmony(nameof(CityLivestockPatch));
                MethodInfo target = AccessTools.Method(typeof(CityWindow), "showStatsRows");
                if (target == null) return;

                harmony.Patch(target,
                    postfix: new HarmonyMethod(GetType(), nameof(after_city_stats)));
                _initialized = true;
            }
            catch (Exception e)
            {
                ModClass.LogWarning("城市牲畜统计行注入失败：" + e.Message);
            }
        }

        private static void after_city_stats(CityWindow __instance)
        {
            try
            {
                City city = __instance.getMetaObject();
                if (city == null || city.data == null) return;

                string summary = CountryIndexData.LivestockSummaryForCity(city.getID());
                if (string.IsNullOrEmpty(summary)) summary = "0";

                if (_showStat == null)
                {
                    _showStat = AccessTools.Method(typeof(StatsWindow), "showStatRow", new[]
                    {
                        typeof(string), typeof(object), typeof(string), typeof(MetaType), typeof(long),
                        typeof(bool), typeof(string), typeof(string), typeof(TooltipDataGetter), typeof(bool)
                    });
                }
                if (_showStat == null) return;

                // 城市性质（游牧 / 农耕）：扩展模块 写入 city.data.ext1_city_kind；无则显示 —
                string cityKind = string.Empty;
                try { city.data.get("ext1_city_kind", out cityKind, string.Empty); } catch { }
                string kindText = cityKind == "nomadic" ? "游牧"
                    : cityKind == "agrarian" ? "农耕"
                    : cityKind == "commercial" ? "商业"
                    : cityKind == "colony" ? "殖民地"
                    : cityKind == "stronghold" ? "据点" : "—";
                // 殖民地再标出 农耕/游牧 子类（ext1_colony_nature）
                if (cityKind == "colony")
                {
                    try
                    {
                        string cn = "";
                        city.data.get("ext1_colony_nature", out cn, "");
                        if (!string.IsNullOrEmpty(cn))
                            kindText = cn.Trim().ToLowerInvariant() == "nomadic" ? "殖民地（游牧）" : "殖民地（农耕）";
                    }
                    catch { }
                }
                _showStat.Invoke(__instance, new object[]
                {
                    "城市性质", kindText, UiPalette.GoldHex, MetaType.None, -1L, false,
                    "iconKingdomList", null, null, false
                });

                // 金库（实时）：城市 gold 资源（amount_gold 是属性，不是方法）
                int goldNow = 0;
                try { goldNow = city.amount_gold; } catch { }
                _showStat.Invoke(__instance, new object[]
                {
                    "库存黄金", goldNow.ToString(), UiPalette.GoldHex, MetaType.None, -1L, false,
                    "iconMoney", null, null, false
                });

                // 2026-12-25 全物财政：真正可用于工资/维护/纳税的是城账财政信用，不是仓库里的实体黄金。
                int fiscalCredit = 0;
                try { city.data.get("ext1_fiscal_credit", out fiscalCredit, 0); } catch { fiscalCredit = 0; }
                _showStat.Invoke(__instance, new object[]
                {
                    "财政信用", Math.Max(0, fiscalCredit).ToString(), UiPalette.GoldHex, MetaType.None, -1L, false,
                    "iconMoney", null, null, false
                });

                // 繁荣度（扩展模块 经济系统写入 city.data.ext1_econ_prosperity；还没算过则 —）
                int prosperity = -1;
                try { city.data.get("ext1_econ_prosperity", out prosperity, -1); } catch { }
                string prosText = prosperity < 0 ? "—" : prosperity.ToString();
                string prosColor = prosperity < 0 ? "#8A8A8A"
                    : prosperity >= 70 ? "#FFD966"
                    : prosperity >= 40 ? "#9FD3E8" : "#E69A5B";
                _showStat.Invoke(__instance, new object[]
                {
                    "繁荣度", prosText, prosColor, MetaType.None, -1L, false,
                    "iconKingdomList", null, null, false
                });

                _showStat.Invoke(__instance, new object[]
                {
                    "牲畜", summary, UiPalette.GoldHex, MetaType.None, -1L, false,
                    "iconKingdomList", null, null, false
                });
            }
            catch (Exception e)
            {
                ModClass.LogWarning("城市牲畜统计行失败：" + e.Message);
            }
        }
    }
}
