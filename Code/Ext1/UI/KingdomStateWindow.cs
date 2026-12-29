using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UI;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.Economy;

namespace ZongFaZhiExt.UI
{
    /// <summary>
    /// 2026-12-26 王国状态：挂在「宗法制」底栏的阅读器宽窗。
    /// 表册沿用本体纸墨金风格；每行是一个现存文明王国，点击向下展开该国的
    /// 财政家底、上年度税册/支出与城际贫富差距，再点收起。
    /// </summary>
    internal static class KingdomStateWindow
    {
        private const float DesignWidth = 980f;
        private const float DesignHeight = 720f;
        private const float LeftPad = 22f;
        private const float RightPad = 22f;
        private const float ToolbarHeight = 42f;
        private const float HeaderHeight = 32f;
        private const float RowHeight = 36f;
        private const float FooterHeight = 36f;
        private const float DetailHeight = 326f;
        private const int PageSize = 6;
        private const float ContentWidth = DesignWidth - LeftPad - RightPad;

        // 表列（相对内容区左边缘）。数值列右对齐，便于纵向读数。
        private const float ColName = 0f, ColCities = 158f, ColPopulation = 215f,
            ColTreasury = 294f, ColHousehold = 395f, ColTax = 510f, ColGini = 615f, ColWatch = 720f;

        private enum SortMode { Population, Treasury, Household, Tax, Gap, Name }

        private static object _window;
        private static RectTransform _content;
        private static List<KingdomStateSnapshot> _data = new List<KingdomStateSnapshot>();
        private static string _error;
        private static SortMode _sort = SortMode.Population;
        private static int _page;
        private static long _expandedId = -1L;

        public static bool IsOpen { get { return _window != null; } }

        public static void Open(Transform pAnchor)
        {
            if (!UiBridge.IsAvailable)
            {
                ExtLog.Warn("KingdomStateWindow: 界面工具不可用，无法打开");
                return;
            }
            if (pAnchor == null) return;
            Close();
            _window = UiBridge.OpenReader(pAnchor, "王国状态", DesignWidth, DesignHeight, OnClosed);
            if (_window == null)
            {
                ExtLog.Warn("KingdomStateWindow: 窗口创建失败");
                return;
            }
            _content = UiBridge.Content(_window);
            if (_content == null)
            {
                ExtLog.Warn("KingdomStateWindow: 取不到内容容器");
                Close();
                return;
            }
            _page = 0;
            _expandedId = -1L;
            Reload();
        }

        private static void OnClosed()
        {
            _window = null;
            _content = null;
            _data = new List<KingdomStateSnapshot>();
            _expandedId = -1L;
        }

        public static void Close()
        {
            try
            {
                if (_window is MonoBehaviour mb && mb != null) UnityEngine.Object.Destroy(mb.gameObject);
            }
            catch { }
            _window = null;
            _content = null;
        }

        private static void Reload()
        {
            _data = KingdomStateData.Collect(out _error);
            if (!string.IsNullOrEmpty(_error)) ExtLog.Warn("KingdomStateWindow: 读取王国状态失败 " + _error);
            bool stillThere = false;
            for (int i = 0; i < _data.Count; i++) if (_data[i].id == _expandedId) { stillThere = true; break; }
            if (!stillThere) _expandedId = -1L;
            ApplySort();
            int pages = Mathf.Max(1, Mathf.CeilToInt(_data.Count / (float)PageSize));
            if (_page >= pages) _page = pages - 1;
            if (_page < 0) _page = 0;
            Render();
        }

        private static void ApplySort()
        {
            if (_data == null) return;
            _data.Sort(delegate (KingdomStateSnapshot a, KingdomStateSnapshot b)
            {
                int r;
                switch (_sort)
                {
                    case SortMode.Treasury: r = b.treasury.CompareTo(a.treasury); break;
                    case SortMode.Household: r = b.residentSavings.CompareTo(a.residentSavings); break;
                    case SortMode.Tax: r = b.taxTotal.CompareTo(a.taxTotal); break;
                    case SortMode.Gap: r = b.gini.CompareTo(a.gini); break;
                    case SortMode.Name: r = string.CompareOrdinal(a.name, b.name); break;
                    default: r = b.population.CompareTo(a.population); break;
                }
                if (r == 0) r = b.population.CompareTo(a.population);
                if (r == 0) r = string.CompareOrdinal(a.name, b.name);
                if (r == 0) r = a.id.CompareTo(b.id);
                return r;
            });
        }

        // ═══════════ 列表 ═══════════

        private static void Render()
        {
            if (_content == null) return;
            UiBridge.Clear(_content);
            float y = 0f;
            RenderToolbar(ref y);
            RenderHeader(ref y);
            y = RenderRows(y);
            RenderFooter();
        }

        private static void RenderToolbar(ref float pY)
        {
            float bw = 86f, bh = 30f, gap = 6f, x = LeftPad;
            AddSortButton(ref x, pY, bw, bh, gap, "按人口", SortMode.Population);
            AddSortButton(ref x, pY, bw, bh, gap, "按国库", SortMode.Treasury);
            AddSortButton(ref x, pY, bw, bh, gap, "按居民", SortMode.Household);
            AddSortButton(ref x, pY, bw, bh, gap, "按税入", SortMode.Tax);
            AddSortButton(ref x, pY, bw, bh, gap, "按差距", SortMode.Gap);
            AddSortButton(ref x, pY, bw, bh, gap, "按国名", SortMode.Name);
            UiBridge.Plate(_content, "btn_kingdom_state_refresh", "重读经济", DesignWidth - RightPad - 100f, pY,
                100f, bh, delegate { Reload(); }, UiBridge.ColorGold, 14f);
            pY += ToolbarHeight;
        }

        private static void AddSortButton(ref float pX, float pY, float pW, float pH, float pGap,
                                          string pLabel, SortMode pMode)
        {
            Color color = _sort == pMode ? UiBridge.ColorGold : UiBridge.ColorText;
            SortMode mode = pMode;
            UiBridge.Plate(_content, "btn_ks_sort_" + pLabel, pLabel, pX, pY, pW, pH,
                delegate { _sort = mode; _page = 0; ApplySort(); Render(); }, color, 14f);
            pX += pW + pGap;
        }

        private static void RenderHeader(ref float pY)
        {
            UiBridge.Hairline(_content, LeftPad, pY, ContentWidth, UiBridge.ColorGold);
            pY += 7f;
            AddHeaderCell("王国", ColName, pY, 150f, TextAnchor.MiddleLeft);
            AddHeaderCell("城市", ColCities, pY, 52f, TextAnchor.MiddleRight);
            AddHeaderCell("人口", ColPopulation, pY, 72f, TextAnchor.MiddleRight);
            AddHeaderCell("国库", ColTreasury, pY, 96f, TextAnchor.MiddleRight);
            AddHeaderCell("居民储蓄", ColHousehold, pY, 110f, TextAnchor.MiddleRight);
            AddHeaderCell("上年税入", ColTax, pY, 100f, TextAnchor.MiddleRight);
            AddHeaderCell("基尼", ColGini, pY, 80f, TextAnchor.MiddleRight);
            AddHeaderCell("王朝财政观察 E/H", ColWatch, pY, 210f, TextAnchor.MiddleLeft);
            pY += HeaderHeight - 7f;
            UiBridge.Hairline(_content, LeftPad, pY - 5f, ContentWidth, UiBridge.ColorGold);
            pY += 4f;
            return;
        }

        private static void AddHeaderCell(string pText, float pX, float pY, float pW, TextAnchor pAnchor)
        {
            Text t = UiBridge.TextAt(_content, pText, 14, pAnchor, UiBridge.ColorGold,
                LeftPad + pX, pY, pW, RowHeight - 8f);
            if (t != null) t.raycastTarget = false;
        }

        private static float RenderRows(float pY)
        {
            if (_data == null || _data.Count == 0)
            {
                string message = !string.IsNullOrEmpty(_error) ? "读取失败：" + _error : "当世暂无成建制的文明王国";
                Text empty = UiBridge.TextAt(_content, message, 17, TextAnchor.MiddleCenter, UiBridge.ColorMuted,
                    LeftPad, pY + 50f, ContentWidth, 40f);
                if (empty != null) empty.raycastTarget = false;
                return pY + 130f;
            }
            int start = _page * PageSize;
            int end = Mathf.Min(start + PageSize, _data.Count);
            for (int i = start; i < end; i++)
            {
                KingdomStateSnapshot s = _data[i];
                bool expanded = s.id == _expandedId;
                float rowY = pY;
                RectTransform row = CreateRow(rowY, s, expanded, (i - start) % 2 == 1);
                AddRowCell(row, (expanded ? "▾ " : "▸ ") + s.name, ColName, 150f, 18,
                    expanded ? UiBridge.ColorGold : UiBridge.ColorText, TextAnchor.MiddleLeft, true);
                AddRowCell(row, s.cityCount.ToString(Inv), ColCities, 52f, 15, UiBridge.ColorMuted, TextAnchor.MiddleRight);
                AddRowCell(row, KingdomStateData.Number(s.population), ColPopulation, 72f, 16, UiBridge.ColorText, TextAnchor.MiddleRight, true);
                AddRowCell(row, KingdomStateData.Number(s.treasury), ColTreasury, 96f, 16, UiBridge.ColorGold, TextAnchor.MiddleRight, true);
                AddRowCell(row, KingdomStateData.Number(s.residentSavings), ColHousehold, 110f, 16, UiBridge.ColorText, TextAnchor.MiddleRight, true);
                AddRowCell(row, s.hasAnnual ? KingdomStateData.Number(s.taxTotal) : "—", ColTax, 100f, 16,
                    s.hasAnnual && s.taxTotal > 0 ? UiBridge.ColorOrange : UiBridge.ColorMuted, TextAnchor.MiddleRight, true);
                AddRowCell(row, s.hasHouseholdSpread ? s.gini.ToString("0.00", Inv) : "—", ColGini, 80f, 16,
                    GapColor(s), TextAnchor.MiddleRight, true);
                AddRowCell(row, WatchText(s), ColWatch, 210f, 14, WatchColor(s), TextAnchor.MiddleLeft);
                pY += RowHeight;
                if (expanded)
                {
                    RenderDetail(s, pY);
                    pY += DetailHeight;
                }
            }
            return pY;
        }

        private static Color GapColor(KingdomStateSnapshot s)
        {
            if (!s.hasHouseholdSpread || s.gini <= 0.0) return UiBridge.ColorMuted;
            if (s.gini >= 0.40) return UiBridge.ColorOrange;
            if (s.gini >= 0.25) return UiBridge.ColorGold;
            return UiBridge.ColorAlive;
        }

        private static Color WatchColor(KingdomStateSnapshot s)
        {
            if (!s.hasAnnual) return UiBridge.ColorMuted;
            if (s.fiscalDistressPermille >= 650 || s.elitePressurePermille >= 800) return UiBridge.ColorOrange;
            if (s.fiscalDistressPermille >= 400 || s.elitePressurePermille >= 700) return UiBridge.ColorGold;
            return UiBridge.ColorMuted;
        }

        private static string WatchText(KingdomStateSnapshot s)
        {
            if (!s.hasDynasty) return "—";
            string phase = KingdomStateData.PhaseName(s.phase);
            if (!s.hasAnnual) return phase + " · E/H待税册";
            return phase + " · E" + s.elitePressurePermille + " H" + s.fiscalDistressPermille;
        }

        private static RectTransform CreateRow(float pY, KingdomStateSnapshot s, bool pExpanded, bool pAlt)
        {
            var go = new GameObject("kingdom_state_row", typeof(RectTransform));
            go.transform.SetParent(_content, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(LeftPad, -pY);
            rt.sizeDelta = new Vector2(ContentWidth, RowHeight);

            var img = go.AddComponent<Image>();
            img.color = new Color(1f, 1f, 1f, 0.02f);
            img.raycastTarget = true;
            var btn = go.AddComponent<Button>();
            btn.targetGraphic = img;
            btn.transition = Selectable.Transition.ColorTint;
            ColorBlock colors = btn.colors;
            colors.normalColor = new Color(1f, 1f, 1f, 0.02f);
            colors.highlightedColor = new Color(1f, 0.84f, 0.42f, 0.42f);
            colors.pressedColor = new Color(1f, 0.72f, 0.30f, 0.62f);
            colors.selectedColor = new Color(1f, 0.84f, 0.42f, 0.42f);
            colors.disabledColor = new Color(1f, 1f, 1f, 0f);
            colors.colorMultiplier = 1f;
            colors.fadeDuration = 0.06f;
            btn.colors = colors;
            long id = s.id;
            btn.onClick.AddListener(delegate { Toggle(id); });

            if (pExpanded || pAlt)
            {
                var bgGo = new GameObject("row_tone", typeof(RectTransform));
                bgGo.transform.SetParent(go.transform, false);
                var bgRt = bgGo.GetComponent<RectTransform>();
                bgRt.anchorMin = Vector2.zero;
                bgRt.anchorMax = Vector2.one;
                bgRt.offsetMin = Vector2.zero;
                bgRt.offsetMax = Vector2.zero;
                var bgImg = bgGo.AddComponent<Image>();
                bgImg.color = pExpanded ? new Color(1f, 0.80f, 0.40f, 0.13f) : new Color(0f, 0f, 0f, 0.045f);
                bgImg.raycastTarget = false;
                bgGo.transform.SetAsFirstSibling();
            }
            return rt;
        }

        private static void Toggle(long pId)
        {
            _expandedId = _expandedId == pId ? -1L : pId;
            Render();
        }

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static void AddRowCell(RectTransform pRow, string pText, float pX, float pW, int pSize,
                                       Color pColor, TextAnchor pAnchor, bool pBold = false)
        {
            Text t = UiBridge.TextAt(pRow, pText, pSize, pAnchor, pColor, pX, 2f, pW, RowHeight - 8f);
            if (t != null)
            {
                t.raycastTarget = false;
                if (pBold) t.fontStyle = FontStyle.Bold;
            }
        }

        // ═══════════ 展开的经济详情 ═══════════

        private static void RenderDetail(KingdomStateSnapshot s, float pY)
        {
            const float panelW = ContentWidth - 16f;
            const float innerW = panelW - 36f;
            var go = new GameObject("kingdom_state_detail", typeof(RectTransform));
            go.transform.SetParent(_content, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(LeftPad + 8f, -(pY + 3f));
            rt.sizeDelta = new Vector2(panelW, DetailHeight - 6f);

            var bg = go.AddComponent<Image>();
            bg.color = new Color(0.07f, 0.065f, 0.055f, 0.24f);
            bg.raycastTarget = false;
            var accentGo = new GameObject("gold_accent", typeof(RectTransform));
            accentGo.transform.SetParent(go.transform, false);
            var accentRt = accentGo.GetComponent<RectTransform>();
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(0f, 1f);
            accentRt.pivot = new Vector2(0f, 1f);
            accentRt.anchoredPosition = new Vector2(0f, -4f);
            accentRt.sizeDelta = new Vector2(2f, DetailHeight - 20f);
            var accent = accentGo.AddComponent<Image>();
            accent.color = UiBridge.ColorGold;
            accent.raycastTarget = false;

            Text title = DText(go.transform, s.name + " · 经济状况", 18, TextAnchor.MiddleLeft,
                UiBridge.ColorGold, 18f, 6f, 430f, 26f, true);
            if (title != null) title.fontStyle = FontStyle.Bold;
            string asOf = s.hasAnnual ? "实时账户 · 最近完整税册第 " + s.taxYear + " 年" : "实时账户 · 税册待年度结账";
            DText(go.transform, asOf, 13, TextAnchor.MiddleRight, UiBridge.ColorMuted,
                340f, 8f, innerW - 322f, 22f);
            UiBridge.Hairline(go.transform, 16f, 37f, innerW, UiBridge.ColorGold);

            // 一、财政家底（实时余额）
            DText(go.transform, "一、财政家底（实时）", 14, TextAnchor.MiddleLeft, UiBridge.ColorGold,
                18f, 44f, 360f, 20f);
            if (s.dormantCities > 0 || s.externalCities > 0)
            {
                string alert = "";
                if (s.dormantCities > 0)
                    alert += "休眠城" + s.dormantCities + "座：居民" + KingdomStateData.Number(s.dormantSavings)
                        + "+城账" + KingdomStateData.Number(s.dormantCityCredit) + "（已计入总账）";
                if (s.externalCities > 0)
                    alert += (alert.Length > 0 ? "；" : "") + "失管压力城" + s.externalCities + "座：居民"
                        + KingdomStateData.Number(s.externalSavings) + "+城账" + KingdomStateData.Number(s.externalCityCredit)
                        + "（不计本国资产，保守计E）";
                DText(go.transform, alert, 13, TextAnchor.MiddleRight, UiBridge.ColorOrange,
                    245f, 45f, innerW - 227f, 20f);
            }
            float colW = innerW / 4f;
            Metric(go.transform, 18f + colW * 0f, 68f, colW, "财政信用总额", KingdomStateData.Number(s.totalCredit), UiBridge.ColorGold);
            Metric(go.transform, 18f + colW * 1f, 68f, colW, "国库余额", KingdomStateData.Number(s.treasury), UiBridge.ColorText);
            Metric(go.transform, 18f + colW * 2f, 68f, colW, "城账信用", KingdomStateData.Number(s.cityCredit), UiBridge.ColorText);
            Metric(go.transform, 18f + colW * 3f, 68f, colW, "居民储蓄", KingdomStateData.Number(s.residentSavings), UiBridge.ColorCyan);
            UiBridge.Hairline(go.transform, 16f, 119f, innerW, UiBridge.ColorLine);

            // 二、上年度税册 + 支出 + E/H
            DText(go.transform, s.hasAnnual ? "二、年度财政　　最近完整税册：第 " + s.taxYear + " 年" : "二、年度财政",
                14, TextAnchor.MiddleLeft, UiBridge.ColorGold, 18f, 125f, innerW, 20f);
            if (s.hasAnnual)
            {
                DText(go.transform, "税入合计 " + KingdomStateData.Number(s.taxTotal)
                    + "　　田赋 " + KingdomStateData.Number(s.landTax)
                    + "　·　人丁 " + KingdomStateData.Number(s.pollTax)
                    + "　·　粮税 " + KingdomStateData.Number(s.foodTax)
                    + "　·　交易 " + KingdomStateData.Number(s.tradeTax),
                    15, TextAnchor.MiddleLeft, UiBridge.ColorText, 18f, 148f, innerW, 22f, true);
                string[] spendLabels = { "公共支出", "居民年回流", "年度应付", "年度欠付", "现金覆盖" };
                string[] spendValues =
                {
                    KingdomStateData.Number(s.publicSpent), KingdomStateData.Number(s.annualIncome),
                    KingdomStateData.Number(s.annualObligation), KingdomStateData.Number(s.annualUnpaid),
                    KingdomStateData.Percent(s.cashCoveragePermille)
                };
                float chipW = innerW / 5f;
                for (int i = 0; i < spendLabels.Length; i++)
                {
                    Color chipColor = i == 3 && s.annualUnpaid > 0 ? UiBridge.ColorOrange : UiBridge.ColorText;
                    DText(go.transform, spendLabels[i] + " " + spendValues[i], 14, TextAnchor.MiddleLeft,
                        chipColor, 18f + i * chipW, 174f, chipW - 4f, 22f);
                }
                DText(go.transform, "王朝财政观察：" + KingdomStateData.PhaseName(s.phase)
                    + "　·　豪强压力 E " + s.elitePressurePermille + "‰"
                    + "　·　财政困窘 H " + s.fiscalDistressPermille + "‰",
                    13, TextAnchor.MiddleLeft, WatchColor(s), 18f, 198f, innerW, 20f);
            }
            else
            {
                DText(go.transform, "尚无完整税册；第一次财政年度结账后显示税入、支出、欠付与王国财政观察。",
                    14, TextAnchor.MiddleLeft, UiBridge.ColorMuted, 18f, 150f, innerW, 23f);
                if (s.hasDynasty)
                    DText(go.transform, "当前王朝阶段：" + KingdomStateData.PhaseName(s.phase) + "　·　E/H 待首个年度样本",
                        13, TextAnchor.MiddleLeft, UiBridge.ColorMuted, 18f, 180f, innerW, 20f);
            }
            UiBridge.Hairline(go.transform, 16f, 223f, innerW, UiBridge.ColorLine);

            // 三、贫富差距：以城的居民账户做分组比较，不虚构个人收入。
            DText(go.transform, "三、贫富差距（按城人均居民储蓄，人口加权）", 14, TextAnchor.MiddleLeft,
                UiBridge.ColorGold, 18f, 229f, innerW, 20f);
            if (!s.hasHouseholdSpread)
            {
                DText(go.transform, "居民账户暂无可比较的储蓄；待工资与粮费流转形成余额后再观察。", 14,
                    TextAnchor.MiddleLeft, UiBridge.ColorMuted, 18f, 257f, innerW, 24f);
            }
            else
            {
                Metric(go.transform, 18f + colW * 0f, 254f, colW, "基尼系数（0=均 1=极不均）",
                    s.gini.ToString("0.00", Inv), GapColor(s));
                string ratio = s.lowPerCapita > 0 ? s.maxMinRatio.ToString("0.0", Inv) + " 倍" : "—（穷城0）";
                Metric(go.transform, 18f + colW * 1f, 254f, colW, "最富 / 最穷城人均", ratio, UiBridge.ColorText);
                Metric(go.transform, 18f + colW * 2f, 254f, colW, "首富城「" + s.topCity + "」储蓄占比",
                    s.topSharePct.ToString("0.0", Inv) + "%", UiBridge.ColorGold);
                Metric(go.transform, 18f + colW * 3f, 254f, colW, "首富城人均 / 全国人均",
                    s.topToMean.ToString("0.0", Inv) + " 倍", UiBridge.ColorText);
            }
            DText(go.transform, "注：居民储蓄含休眠城账户；基尼与人均只排有居民城。税册与财政观察取最近完整年度；差距为城际居民账户，非个人收入普查。",
                12, TextAnchor.MiddleLeft, UiBridge.ColorMuted, 18f, 306f, innerW, 18f);
        }

        private static Text DText(Transform pParent, string pText, int pSize, TextAnchor pAnchor, Color pColor,
                                  float pX, float pY, float pW, float pH, bool pBold = false)
        {
            Text t = UiBridge.TextAt(pParent, pText, pSize, pAnchor, pColor, pX, pY, pW, pH);
            if (t != null)
            {
                t.raycastTarget = false;
                if (pBold) t.fontStyle = FontStyle.Bold;
            }
            return t;
        }

        private static void Metric(Transform pParent, float pX, float pY, float pW, string pLabel, string pValue, Color pColor)
        {
            DText(pParent, pLabel, 12, TextAnchor.MiddleLeft, UiBridge.ColorMuted, pX, pY, pW - 8f, 18f);
            Text v = DText(pParent, pValue, 18, TextAnchor.MiddleLeft, pColor, pX, pY + 17f, pW - 8f, 26f, true);
            if (v != null) v.fontStyle = FontStyle.Bold;
        }

        // ═══════════ 底栏与翻页 ═══════════

        private static void RenderFooter()
        {
            float fy = DesignHeight - FooterHeight;
            UiBridge.Hairline(_content, LeftPad, fy - 8f, ContentWidth, UiBridge.ColorLine);
            int total = _data != null ? _data.Count : 0;
            int cities = 0, people = 0; long credit = 0;
            if (_data != null)
                for (int i = 0; i < _data.Count; i++)
                {
                    cities += _data[i].cityCount; people += _data[i].population; credit += _data[i].totalCredit;
                }
            int dormantWorldCities = 0, dormantWorldSavings = 0, dormantWorldCredit = 0;
            long worldTotal = FiscalCreditSystem.CurrentWorldLedgerTotal(out dormantWorldCities, out dormantWorldSavings, out dormantWorldCredit);
            long offList = worldTotal - credit;
            string info = "共 " + total + " 个现存文明王国 · " + cities + " 城（休眠 " + dormantWorldCities + "） · " + KingdomStateData.Number(people)
                + " 人 · 全账信用 " + worldTotal.ToString("N0", Inv)
                + (offList != 0 ? "（另有账外/非列表 " + offList.ToString("N0", Inv) + "）" : "") + " · 点击王国展开";
            Color infoColor = UiBridge.ColorMuted;
            if (FiscalCreditSystem.FiscalAuditMismatchYears > 0)
            {
                info = "总账审计警示：不符 " + FiscalCreditSystem.FiscalAuditMismatchYears + " 年 · 最近守恒差 "
                    + FiscalCreditSystem.FiscalAuditLastGap.ToString("N0", Inv) + " · 全账信用 "
                    + worldTotal.ToString("N0", Inv) + " · 请查FiscalAudit日志";
                infoColor = UiBridge.ColorOrange;
            }
            Text line = UiBridge.TextAt(_content, info, 13, TextAnchor.MiddleLeft, infoColor,
                LeftPad, fy, 760f, 26f);
            if (line != null) line.raycastTarget = false;
            int pages = Mathf.Max(1, Mathf.CeilToInt(total / (float)PageSize));
            float bx = DesignWidth - RightPad - 76f;
            UiBridge.Plate(_content, "btn_ks_next", "下一页", bx, fy, 76f, 26f,
                delegate { if (_page + 1 < pages) { _page++; _expandedId = -1L; Render(); } }, UiBridge.ColorText, 14f);
            bx -= 84f;
            UiBridge.Plate(_content, "btn_ks_prev", "上一页", bx, fy, 76f, 26f,
                delegate { if (_page > 0) { _page--; _expandedId = -1L; Render(); } }, UiBridge.ColorText, 14f);
        }
    }
}
