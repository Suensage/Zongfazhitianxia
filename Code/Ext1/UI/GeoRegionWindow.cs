using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
using ZongFaZhiExt.Core;
using ZongFaZhiExt.Patches;

namespace ZongFaZhiExt.UI
{
    /// <summary>
    /// 地理大区窗口：模仿原版国家界面的结构（列表 + 点开详情）。
    ///
    /// 结构与原版 <c>KingdomWindow</c> 对应关系：
    ///   原版「国家列表」→ 本窗口的大区列表
    ///   原版「国家详情」→ 本窗口的大区详情
    ///
    /// 去掉国家才有的属性：
    ///   ✗ 国王 / 制度 / 外交 / 战争 / 军队 / 首都 / 国号 / 王室
    ///   ✓ 面积、人口、城市数、所属政权、地形、是否合格、称帝所需比例
    /// </summary>
    internal static class GeoRegionWindow
    {
        private const float DesignWidth = 940f;
        private const float DesignHeight = 720f;

        private const float LeftPad = 22f;
        private const float RightPad = 22f;
        private const float RowHeight = 40f;
        private const float HeaderHeight = 34f;
        private const float FooterHeight = 38f;
        private const int PageSize = 12;

        // 列表列位置
        private const float ColName = 0f;
        private const float ColLand = 200f;
        private const float ColPercent = 320f;
        private const float ColCities = 420f;
        private const float ColPop = 520f;
        private const float ColStatus = 640f;
        private const float ColKingdoms = 750f;

        private static object _window;
        private static RectTransform _content;
        private static int _page;
        private static GeoRegion.Area _selected;
        private static bool _detailMode;

        public static bool IsOpen { get { return _window != null; } }

        public static void Open(Transform pAnchor)
        {
            if (!UiBridge.IsAvailable || pAnchor == null) return;

            Close();

            // 确保大区数据就绪（不强制开启地图填色，由「显示大区」开关控制）
            if (!GeoRegionMapPainter.BuildAreas())
            {
                TryToast("无法读取大区数据，请先进入世界。");
                return;
            }

            _window = UiBridge.OpenReader(pAnchor, "天下大区", DesignWidth, DesignHeight, OnClosed);
            if (_window == null)
            {
                ExtLog.Warn("GeoRegionWindow: 窗口创建失败");
                return;
            }

            _content = UiBridge.Content(_window);
            if (_content == null)
            {
                Close();
                return;
            }

            _page = 0;
            _selected = null;
            _detailMode = false;
            Render();
        }

        private static void OnClosed()
        {
            _window = null;
            _content = null;
            _selected = null;
        }

        public static void Close()
        {
            try
            {
                if (_window is MonoBehaviour mb && mb != null)
                    UnityEngine.Object.Destroy(mb.gameObject);
            }
            catch { }

            _window = null;
            _content = null;

            // 注意：关闭窗口不关闭地图填色，由「显示大区」开关独立控制
        }

        private static void TryToast(string pMsg)
        {
            try { WorldTip.showNowTop(pMsg, false); }
            catch { ExtLog.Warn(pMsg); }
        }

        // ═══════════ 渲染 ═══════════

        private static void Render()
        {
            if (_content == null) return;
            UiBridge.Clear(_content);

            if (_detailMode && _selected != null) RenderDetail();
            else RenderList();
        }

        private static void RenderList()
        {
            List<GeoRegion.Area> areas = GeoRegionMapPainter.Areas;
            if (areas == null) { Close(); return; }

            // 只显示主体大区
            var list = new List<GeoRegion.Area>();
            foreach (GeoRegion.Area a in areas) if (!a.isFragment) list.Add(a);

            float y = 0f;

            int worldLand = GeoRegion.WorldLand();
            int qualified = 0;
            foreach (GeoRegion.Area a in list) if (a.qualifies) qualified++;

            string summary = $"共 {list.Count} 个大区 · 合格 {qualified} 个 · 全图陆地 {worldLand} 格 · " +
                             $"门槛 1/15（{GeoRegion.MIN_AREA_RATIO:P1}）";
            Text st = UiBridge.TextAt(_content, summary, 15, TextAnchor.MiddleLeft,
                UiBridge.ColorMuted, LeftPad, y, DesignWidth - LeftPad - RightPad, 26f);
            if (st != null) st.raycastTarget = false;
            y += 32f;

            UiBridge.Hairline(_content, LeftPad, y, DesignWidth - LeftPad - RightPad, UiBridge.ColorGold);
            y += 8f;

            AddHeadCell("大区", ColName, y, 190f);
            AddHeadCell("面积", ColLand, y, 110f);
            AddHeadCell("占比", ColPercent, y, 90f);
            AddHeadCell("城", ColCities, y, 90f);
            AddHeadCell("人口", ColPop, y, 110f);
            AddHeadCell("状态", ColStatus, y, 100f);
            AddHeadCell("政权", ColKingdoms, y, 120f);

            y += HeaderHeight - 10f;
            UiBridge.Hairline(_content, LeftPad, y, DesignWidth - LeftPad - RightPad, UiBridge.ColorGold);
            y += 10f;

            int start = _page * PageSize;
            int end = Mathf.Min(start + PageSize, list.Count);

            for (int i = start; i < end; i++)
            {
                GeoRegion.Area a = list[i];
                RectTransform row = CreateRow(y, delegate { OpenDetail(a); });

                // 色块：代表该大区在地图上的颜色
                TryAddColorSwatch(row, a.mapColor);

                float ty = 5f;

                AddRowCell(row, a.name, ColName + 26f, ty, 170f, 17, UiBridge.ColorText, true);
                AddRowCell(row, a.land.ToString("N0"), ColLand, ty, 110f, 16, UiBridge.ColorGold, true);

                string pct = worldLand > 0 ? (a.land * 100f / worldLand).ToString("F1") + "%" : "—";
                AddRowCell(row, pct, ColPercent, ty, 90f, 15, UiBridge.ColorMuted);

                AddRowCell(row, a.cityCount.ToString(), ColCities, ty, 90f, 15, UiBridge.ColorText);

                AddRowCell(row, a.kingdomCount.ToString(), ColKingdoms, ty, 120f, 15,
                    a.kingdomCount > 0 ? UiBridge.ColorOrange : UiBridge.ColorMuted);

                string status = !a.enabled ? "未启用"
                    : a.qualifies ? "可称帝" : "面积不足";
                Color statusColor = !a.enabled ? UiBridge.ColorMuted
                    : a.qualifies ? UiBridge.ColorAlive
                    : UiBridge.ColorOrange;
                AddRowCell(row, status, ColStatus, ty, 110f, 15, statusColor);

                // 人口列放在最后写，避免与其它列冲突
                int pop = CountPopulationInArea(a);
                AddRowCell(row, pop.ToString("N0"), ColPop, ty, 110f, 16,
                    pop > 0 ? UiBridge.ColorCyan : UiBridge.ColorMuted);

                y += RowHeight;
            }

            // 页脚
            float fy = DesignHeight - FooterHeight;
            UiBridge.Hairline(_content, LeftPad, fy - 10f, DesignWidth - LeftPad - RightPad, UiBridge.ColorGold);

            int pages = Mathf.Max(1, Mathf.CeilToInt(list.Count / (float)PageSize));
            Text ft = UiBridge.TextAt(_content,
                $"第 {_page + 1}/{pages} 页 · 点击任意大区：地图高亮并查看详情",
                14, TextAnchor.MiddleLeft, UiBridge.ColorMuted, LeftPad, fy, 520f, 26f);
            if (ft != null) ft.raycastTarget = false;

            float bx = DesignWidth - RightPad - 220f;

            // 关闭大区视图
            UiBridge.Plate(_content, "btn_exit_map", "退出填色", bx, fy, 100f, 28f,
                delegate { Close(); }, UiBridge.ColorOrange, 15f);

            bx += 108f;
            UiBridge.Plate(_content, "btn_next", "下一页", bx, fy, 84f, 28f,
                delegate { if (_page + 1 < pages) { _page++; Render(); } },
                UiBridge.ColorText, 15f);

            bx -= 92f;
            UiBridge.Plate(_content, "btn_prev", "上一页", bx, fy, 84f, 28f,
                delegate { if (_page > 0) { _page--; Render(); } },
                UiBridge.ColorText, 15f);
        }

        private static void OpenDetail(GeoRegion.Area pArea)
        {
            _selected = pArea;
            _detailMode = true;

            // 地图高亮该大区
            GeoRegionMapPainter.Selected = pArea;
            GeoRegionMapPainter.Refresh();

            Render();
        }

        // ═══════════ 详情 ═══════════

        private static void RenderDetail()
        {
            GeoRegion.Area a = _selected;
            if (a == null) { _detailMode = false; RenderList(); return; }

            int worldLand = GeoRegion.WorldLand();
            float y = 0f;

            // 返回按钮
            UiBridge.Plate(_content, "btn_back", "◀ 返回列表", LeftPad, y, 110f, 28f,
                delegate
                {
                    _detailMode = false;
                    _selected = null;
                    GeoRegionMapPainter.Selected = null;
                    GeoRegionMapPainter.Refresh();
                    Render();
                }, UiBridge.ColorText, 15f);

            // 大区名 + 色块
            TryAddColorSwatchAt(_content, a.mapColor, LeftPad + 126f, y + 2f, 24f, 24f);

            Text title = UiBridge.TextAt(_content, a.name, 24, TextAnchor.MiddleLeft,
                UiBridge.ColorText, LeftPad + 158f, y - 2f, 400f, 32f, true);
            if (title != null) { title.raycastTarget = false; title.fontStyle = FontStyle.Bold; }

            string qual = !a.enabled ? "未启用（区内无国家）"
                : a.qualifies ? "合格大区" : "面积不足";
            Text qt = UiBridge.TextAt(_content, qual, 15, TextAnchor.MiddleRight,
                !a.enabled ? UiBridge.ColorMuted
                    : a.qualifies ? UiBridge.ColorAlive : UiBridge.ColorOrange,
                DesignWidth - RightPad - 220f, y + 3f, 220f, 26f);
            if (qt != null) qt.raycastTarget = false;

            y += 42f;
            UiBridge.Hairline(_content, LeftPad, y, DesignWidth - LeftPad - RightPad, UiBridge.ColorGold);
            y += 12f;

            // ── 属性网格（去掉了国家才有的 цар 王/制度/外交/军队/首都）──
            float colW = (DesignWidth - LeftPad - RightPad) / 3f;
            float rowH = 46f;

            AddMetric("面积", a.land.ToString("N0") + " 格", LeftPad, y, colW, UiBridge.ColorGold);
            AddMetric("占全图", worldLand > 0 ? (a.land * 100f / worldLand).ToString("F2") + "%" : "—",
                LeftPad + colW, y, colW, UiBridge.ColorMuted);
            AddMetric("地形", TerrainName(a.terrain), LeftPad + colW * 2, y, colW, UiBridge.ColorCyan);
            y += rowH;

            int cities = a.cityCount;
            int pop = CountPopulationInArea(a);
            int kingdoms = a.kingdomCount;

            AddMetric("城市", cities.ToString(), LeftPad, y, colW, UiBridge.ColorText);
            AddMetric("人口", pop.ToString("N0"), LeftPad + colW, y, colW, UiBridge.ColorCyan);
            AddMetric("政权", kingdoms + " 个", LeftPad + colW * 2, y, colW,
                kingdoms > 0 ? UiBridge.ColorOrange : UiBridge.ColorMuted);
            y += rowH;

            // 称帝门槛信息
            string threshold;
            if (a.qualifies)
            {
                int needLand = Mathf.CeilToInt(a.land * 0.40f);
                int needPop = Mathf.CeilToInt(pop * 0.50f);
                threshold = $"首都位于本大区的国家，需占本区陆地 {needLand} 格（40%）且人口 {needPop} 人（50%）方可称帝";
            }
            else
            {
                threshold = "本区面积不足全图 1/15，区内国家无法称帝";
            }
            Text th = UiBridge.TextAt(_content, threshold, 15, TextAnchor.UpperLeft,
                a.qualifies ? UiBridge.ColorMuted : UiBridge.ColorOrange,
                LeftPad, y, DesignWidth - LeftPad - RightPad, 46f);
            if (th != null) { th.raycastTarget = false; th.horizontalOverflow = HorizontalWrapMode.Wrap; }
            y += 56f;

            // 并入的碎片
            if (a.annexed != null && a.annexed.Count > 0)
            {
                UiBridge.Hairline(_content, LeftPad, y, DesignWidth - LeftPad - RightPad, UiBridge.ColorLine);
                y += 10f;

                Text ah = UiBridge.TextAt(_content, $"并入的岛屿（{a.annexed.Count} 块，{a.annexedLand} 格）",
                    15, TextAnchor.MiddleLeft, UiBridge.ColorGold, LeftPad, y,
                    DesignWidth - LeftPad - RightPad, 24f);
                if (ah != null) ah.raycastTarget = false;
                y += 26f;

                var sb = new StringBuilder();
                int shown = 0;
                foreach (GeoRegion.Area f in a.annexed)
                {
                    if (shown++ >= 24) { sb.Append(" …"); break; }
                    sb.Append(f.land).Append("格·距").Append(f.annexDistance).Append("　");
                }
                Text af = UiBridge.TextAt(_content, sb.ToString(), 14, TextAnchor.UpperLeft,
                    UiBridge.ColorMuted, LeftPad, y, DesignWidth - LeftPad - RightPad, 60f);
                if (af != null)
                {
                    af.raycastTarget = false;
                    af.horizontalOverflow = HorizontalWrapMode.Wrap;
                }
                y += 66f;
            }

            // 所属王国列表
            UiBridge.Hairline(_content, LeftPad, y, DesignWidth - LeftPad - RightPad, UiBridge.ColorLine);
            y += 10f;

            Text kh = UiBridge.TextAt(_content, "本区内的地方政权", 15, TextAnchor.MiddleLeft,
                UiBridge.ColorGold, LeftPad, y, DesignWidth - LeftPad - RightPad, 24f);
            if (kh != null) kh.raycastTarget = false;
            y += 28f;

            var kings = ListKingdomsInArea(a);
            if (kings.Count == 0)
            {
                Text none = UiBridge.TextAt(_content, "（本区暂无成建制的王国）", 15, TextAnchor.MiddleLeft,
                    UiBridge.ColorMuted, LeftPad + 8f, y, DesignWidth - LeftPad - RightPad, 24f);
                if (none != null) none.raycastTarget = false;
            }
            else
            {
                int count = 0;
                foreach (string k in kings)
                {
                    if (count >= 8) break;
                    Text kt = UiBridge.TextAt(_content, k, 15, TextAnchor.MiddleLeft,
                        UiBridge.ColorText, LeftPad + 8f, y, DesignWidth - LeftPad - RightPad, 24f);
                    if (kt != null) kt.raycastTarget = false;
                    y += 24f;
                    count++;
                }
            }
        }

        private static void AddMetric(string pLabel, string pValue, float pX, float pY,
                                       float pW, Color pColor)
        {
            Text l = UiBridge.TextAt(_content, pLabel, 13, TextAnchor.MiddleLeft,
                UiBridge.ColorMuted, pX, pY, pW, 20f);
            if (l != null) l.raycastTarget = false;

            Text v = UiBridge.TextAt(_content, pValue, 19, TextAnchor.MiddleLeft,
                pColor, pX, pY + 18f, pW, 26f, true);
            if (v != null) { v.raycastTarget = false; v.fontStyle = FontStyle.Bold; }
        }

        private static string TerrainName(GeoRegion.TerrainKind pKind)
        {
            switch (pKind)
            {
                case GeoRegion.TerrainKind.Desert: return "沙漠";
                case GeoRegion.TerrainKind.Grass: return "草原";
                case GeoRegion.TerrainKind.Forest: return "森林";
                case GeoRegion.TerrainKind.Ice: return "冰原";
                case GeoRegion.TerrainKind.Swamp: return "沼泽";
                case GeoRegion.TerrainKind.Mountain: return "山地";
                case GeoRegion.TerrainKind.Mystic: return "异境";
                default: return "混合";
            }
        }

        // ═══════════ 统计 ═══════════

        private static int CountPopulationInArea(GeoRegion.Area pArea)
        {
            try { return GeoRegion.AreaSapientPopulation(pArea); }
            catch { return 0; }
        }

        private static List<string> ListKingdomsInArea(GeoRegion.Area pArea)
        {
            var result = new List<string>();
            try
            {
                if (World.world == null || World.world.kingdoms == null) return result;

                var tileSet = new HashSet<WorldTile>(GeoRegion.AllTilesOf(pArea));

                foreach (Kingdom k in World.world.kingdoms.list)
                {
                    if (k == null || k.data == null) continue;

                    // 该王国在大区内有城市吗
                    int cities = 0;
                    try
                    {
                        foreach (City c in k.cities)
                        {
                            if (c == null) continue;
                            WorldTile t = null;
                            try { t = c.getTile(); } catch { }
                            if (t != null && tileSet.Contains(t)) cities++;
                        }
                    }
                    catch { }

                    if (cities > 0)
                    {
                        string nm = "?";
                        try { nm = k.name ?? "?"; } catch { }
                        result.Add($"{nm}　（{cities} 城）");
                    }
                }
            }
            catch { }
            return result;
        }

        // ═══════════ 控件辅助 ═══════════

        private static RectTransform CreateRow(float pY, Action pOnClick)
        {
            var go = new GameObject("row", typeof(RectTransform));
            go.transform.SetParent(_content, false);

            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(LeftPad, -pY);
            rt.sizeDelta = new Vector2(DesignWidth - LeftPad - RightPad, RowHeight);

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

            Action cb = pOnClick;
            btn.onClick.AddListener(delegate { if (cb != null) cb(); });

            return rt;
        }

        private static void TryAddColorSwatch(RectTransform pRow, Color pColor)
        {
            TryAddColorSwatchAt(pRow, pColor, 8f, 9f, 14f, 22f);
        }

        private static void TryAddColorSwatchAt(Transform pParent, Color pColor,
                                                 float pX, float pY, float pW, float pH)
        {
            try
            {
                var go = new GameObject("swatch", typeof(RectTransform));
                go.transform.SetParent(pParent, false);

                var rt = go.GetComponent<RectTransform>();
                rt.anchorMin = new Vector2(0f, 1f);
                rt.anchorMax = new Vector2(0f, 1f);
                rt.pivot = new Vector2(0f, 1f);
                rt.anchoredPosition = new Vector2(pX, -pY);
                rt.sizeDelta = new Vector2(pW, pH);

                var img = go.AddComponent<Image>();
                img.color = new Color(pColor.r, pColor.g, pColor.b, 1f);
                img.raycastTarget = false;
            }
            catch { }
        }

        private static void AddHeadCell(string pText, float pX, float pY, float pW)
        {
            Text t = UiBridge.TextAt(_content, pText, 14, TextAnchor.MiddleLeft,
                UiBridge.ColorGold, LeftPad + pX, pY, pW, 24f);
            if (t != null) t.raycastTarget = false;
        }

        private static void AddRowCell(RectTransform pRow, string pText, float pX, float pY,
                                        float pW, int pSize, Color pColor, bool pBold = false)
        {
            Text t = UiBridge.TextAt(pRow, pText, pSize, TextAnchor.MiddleLeft,
                pColor, pX, pY, pW, RowHeight - 10f);
            if (t != null)
            {
                t.raycastTarget = false;
                if (pBold) t.fontStyle = FontStyle.Bold;
            }
        }
    }
}
