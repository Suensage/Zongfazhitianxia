using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using ZongFaZhiExt.Core;

namespace ZongFaZhiExt.UI
{
    /// <summary>
    /// 需求②：姓氏谱系窗口（复刻宗法制「往昔之国」目录宽窗风格）。
    ///
    /// 结构参照本体 IndexWindowBase 的口径：
    ///   UiWindow.OpenReader 提供外壳（纸张、边框、标题栏）
    ///   ┌ 工具带（Plate 按钮：全部 / 人口 / 王国 / 氏族 四种排序）
    ///   ├ 固定表头
    ///   ├ 行列表（隔行底色，分页显示）
    ///   └ 底部注条（总数统计 + 翻页）
    ///
    /// 说明：本类不继承本体 UI 基类（internal 不可见），
    /// 而是通过 UiBridge 反射调用本体的控件构造器，效果一致但完全独立。
    /// </summary>
    internal static class SurnameWindow
    {
        // 设计尺寸（与本体 Reader 口径一致）
        private const float DesignWidth = 980f;
        private const float DesignHeight = 720f;

        // 布局常量
        private const float TitleHeight = 40f;
        private const float ToolbarHeight = 44f;
        private const float HeaderHeight = 32f;
        private const float RowHeight = 34f;
        private const float FooterHeight = 36f;
        private const float LeftPad = 22f;
        private const float RightPad = 22f;
        private const int PageSize = 16;

        // 列位置（设计单位，从内容区左边缘起算）
        private const float ColSurname = 0f;
        private const float ColLiving = 210f;
        private const float ColMales = 350f;
        private const float ColKingdoms = 490f;
        private const float ColClans = 620f;
        private const float ColNames = 720f;

        private static object _window;
        private static RectTransform _content;

        private static List<SurnameStats.Entry> _data = new List<SurnameStats.Entry>();
        private static int _page;
        private static SortMode _sort = SortMode.Living;
        private static string _error;

        private enum SortMode { Living, Kingdoms, Clans, Name }

        public static bool IsOpen { get { return _window != null; } }

        /// <summary>打开窗口。anchor 通常是触发按钮所在窗口的 transform。</summary>
        public static void Open(Transform pAnchor)
        {
            if (!UiBridge.IsAvailable)
            {
                ExtLog.Warn("SurnameWindow: 界面工具不可用，无法打开");
                return;
            }
            if (pAnchor == null) return;

            Close();

            _window = UiBridge.OpenReader(pAnchor, "姓氏谱系", DesignWidth, DesignHeight, OnClosed);
            if (_window == null)
            {
                ExtLog.Warn("SurnameWindow: 窗口创建失败");
                return;
            }

            _content = UiBridge.Content(_window);
            if (_content == null)
            {
                ExtLog.Warn("SurnameWindow: 取不到内容容器");
                Close();
                return;
            }

            Reload();
        }

        private static void OnClosed()
        {
            _window = null;
            _content = null;
        }

        public static void Close()
        {
            try
            {
                if (_window != null && _window is UnityEngine.MonoBehaviour mb && mb != null)
                {
                    UnityEngine.Object.Destroy(mb.gameObject);
                }
            }
            catch
            {
            }
            _window = null;
            _content = null;
        }

        /// <summary>重新统计并重建界面。</summary>
        public static void Reload()
        {
            _data = SurnameStats.Collect(out _error);
            if (_error != null) ExtLog.Warn("SurnameWindow: 统计失败 " + _error);
            _page = 0;
            ApplySort();
            Render();
        }

        private static void ApplySort()
        {
            if (_data == null) return;
            switch (_sort)
            {
                case SortMode.Living:
                    _data.Sort((a, b) => b.living.CompareTo(a.living));
                    break;
                case SortMode.Kingdoms:
                    _data.Sort((a, b) =>
                    {
                        int r = b.kingdoms.CompareTo(a.kingdoms);
                        return r != 0 ? r : b.living.CompareTo(a.living);
                    });
                    break;
                case SortMode.Clans:
                    _data.Sort((a, b) =>
                    {
                        int r = b.clans.CompareTo(a.clans);
                        return r != 0 ? r : b.living.CompareTo(a.living);
                    });
                    break;
                case SortMode.Name:
                    _data.Sort((a, b) => string.CompareOrdinal(a.surname, b.surname));
                    break;
            }
        }

        // ---------------- 渲染 ----------------

        private static void Render()
        {
            if (_content == null) return;

            UiBridge.Clear(_content);

            float y = 0f;
            RenderToolbar(ref y);
            RenderHeader(ref y);
            y = RenderRows(y);
            RenderFooter(y);
        }

        private static void RenderToolbar(ref float pY)
        {
            float bw = 118f, bh = 30f, gap = 8f;
            float x = LeftPad;

            AddSortButton(ref x, pY, bw, bh, gap, "全部", SortMode.Living);
            AddSortButton(ref x, pY, bw, bh, gap, "按王国", SortMode.Kingdoms);
            AddSortButton(ref x, pY, bw, bh, gap, "按氏族", SortMode.Clans);
            AddSortButton(ref x, pY, bw, bh, gap, "按姓氏", SortMode.Name);

            // 右侧：重新统计
            UiBridge.Plate(_content, "btn_refresh", "重读", DesignWidth - RightPad - 84f, pY,
                84f, bh, delegate { Reload(); }, UiBridge.ColorText, 15f);

            pY += ToolbarHeight;
        }

        private static void AddSortButton(ref float pX, float pY, float pW, float pH, float pGap,
                                          string pLabel, SortMode pMode)
        {
            Color color = _sort == pMode ? UiBridge.ColorGold : UiBridge.ColorText;
            SortMode mode = pMode;
            UiBridge.Plate(_content, "btn_" + pLabel, pLabel, pX, pY, pW, pH,
                delegate
                {
                    _sort = mode;
                    _page = 0;
                    ApplySort();
                    Render();
                }, color, 15f);
            pX += pW + pGap;
        }

        private static void RenderHeader(ref float pY)
        {
            UiBridge.Hairline(_content, LeftPad, pY, DesignWidth - LeftPad - RightPad, UiBridge.ColorGold);
            pY += 6f;

            const float cy = 0f;
            const int size = 14;

            Color hc = UiBridge.ColorGold;
            AddCell("姓氏", ColSurname, pY + cy, 190f, size, hc, false);
            AddCell("人口", ColLiving, pY + cy, 130f, size, hc, false);
            AddCell("男 / 女", ColMales, pY + cy, 130f, size, hc, false);
            AddCell("王国", ColKingdoms, pY + cy, 120f, size, hc, false);
            AddCell("氏族", ColClans, pY + cy, 90f, size, hc, false);
            AddCell("所属政权", ColNames, pY + cy, 200f, size, hc, false);

            pY += HeaderHeight;

            UiBridge.Hairline(_content, LeftPad, pY - 6f, DesignWidth - LeftPad - RightPad, UiBridge.ColorGold);
        }

        private static float RenderRows(float pY)
        {
            if (_data == null || _data.Count == 0)
            {
                Text errT = UiBridge.TextAt(_content,
                    _error != null ? ("统计失败：" + _error) : "暂无姓氏数据",
                    17, TextAnchor.MiddleCenter, UiBridge.ColorMuted,
                    LeftPad, pY + 40f, DesignWidth - LeftPad - RightPad, 40f);
                if (errT != null) errT.raycastTarget = false;
                return pY + 110f;
            }

            int start = _page * PageSize;
            int end = Mathf.Min(start + PageSize, _data.Count);

            for (int i = start; i < end; i++)
            {
                SurnameStats.Entry e = _data[i];
                bool alt = ((i - start) % 2) == 1;

                // 1) 先建行容器（带点击 + 悬停高亮）
                RectTransform row = CreateRow(pY, e.surname);

                // 2) 行内文字挂到行容器下，坐标相对行左上角
                float ty = 4f;
                Color main = UiBridge.ColorText;

                if (alt)
                {
                    // 隔行底色：作为行容器内的第一层
                    var bgGo = new GameObject("alt_bg", typeof(RectTransform));
                    bgGo.transform.SetParent(row, false);
                    var bgRt = bgGo.GetComponent<RectTransform>();
                    bgRt.anchorMin = Vector2.zero;
                    bgRt.anchorMax = Vector2.one;
                    bgRt.offsetMin = Vector2.zero;
                    bgRt.offsetMax = Vector2.zero;
                    var bgImg = bgGo.AddComponent<Image>();
                    bgImg.color = new Color(0f, 0f, 0f, 0.035f);
                    bgImg.raycastTarget = false;
                }

                AddRowCell(row, e.surname, ColSurname, ty, 190f, 18, main, true);
                AddRowCell(row, e.living.ToString(), ColLiving, ty, 130f, 17, UiBridge.ColorGold, true);

                string sex = e.male + " / " + e.female;
                AddRowCell(row, sex, ColMales, ty, 130f, 15, UiBridge.ColorMuted, false);

                AddRowCell(row, e.kingdoms > 0 ? e.kingdoms.ToString() : "—", ColKingdoms, ty, 120f, 17,
                    e.kingdoms > 0 ? UiBridge.ColorOrange : UiBridge.ColorMuted, true);

                AddRowCell(row, e.clans > 0 ? e.clans.ToString() : "—", ColClans, ty, 90f, 16,
                    e.clans > 0 ? UiBridge.ColorCyan : UiBridge.ColorMuted, false);

                string names = e.kingdomNames != null && e.kingdomNames.Count > 0
                    ? string.Join("、", e.kingdomNames.ToArray())
                    : "—";
                AddRowCell(row, names, ColNames, ty, 220f, 14, UiBridge.ColorMuted, false);

                pY += RowHeight;
            }

            return pY;
        }

        /// <summary>建一行：透明底 + Button(ColorTint 高亮)，返回其 RectTransform。</summary>
        private static RectTransform CreateRow(float pY, string pSurname)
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
            // 悬停：明显可见的金色高亮（灰底上要一眼能看出来）
            colors.highlightedColor = new Color(1f, 0.84f, 0.42f, 0.42f);
            colors.pressedColor = new Color(1f, 0.72f, 0.30f, 0.62f);
            colors.selectedColor = new Color(1f, 0.84f, 0.42f, 0.42f);
            colors.disabledColor = new Color(1f, 1f, 1f, 0f);
            colors.colorMultiplier = 1f;
            colors.fadeDuration = 0.06f;
            btn.colors = colors;

            string surname = pSurname;
            btn.onClick.AddListener(delegate { OpenDetail(surname); });

            return rt;
        }

        /// <summary>行内单元格：坐标相对行容器。</summary>
        private static void AddRowCell(RectTransform pRow, string pText, float pX, float pY,
                                        float pW, int pSize, Color pColor, bool pBold = false)
        {
            Text t = UiBridge.TextAt(pRow, pText, pSize, TextAnchor.MiddleLeft,
                pColor, pX, pY, pW, RowHeight - 8f);
            if (t != null)
            {
                t.raycastTarget = false;
                if (pBold) t.fontStyle = FontStyle.Bold;
            }
        }

        private static void RenderFooter(float pY)
        {
            float fy = DesignHeight - FooterHeight;

            UiBridge.Hairline(_content, LeftPad, fy - 8f, DesignWidth - LeftPad - RightPad, UiBridge.ColorLine);

            int total = _data != null ? _data.Count : 0;
            int totalPeople = 0;
            if (_data != null) foreach (SurnameStats.Entry e in _data) totalPeople += e.living;

            int pages = Mathf.Max(1, Mathf.CeilToInt(total / (float)PageSize));

            string info = $"共 {total} 个姓氏 · {totalPeople} 人 · 第 {_page + 1}/{pages} 页 · 点击姓氏查看名人";
            UiBridge.TextAt(_content, info, 14, TextAnchor.MiddleLeft, UiBridge.ColorMuted,
                LeftPad, fy, 520f, 26f);

            float bx = DesignWidth - RightPad - 76f;
            UiBridge.Plate(_content, "btn_next", "下一页", bx, fy,
                76f, 26f, delegate
                {
                    if (_page + 1 < pages) { _page++; Render(); }
                }, UiBridge.ColorText, 14f);

            bx -= 84f;
            UiBridge.Plate(_content, "btn_prev", "上一页", bx, fy,
                76f, 26f, delegate
                {
                    if (_page > 0) { _page--; Render(); }
                }, UiBridge.ColorText, 14f);
        }

        private static void AddCell(string pText, float pX, float pY, float pW, int pSize,
                                     Color pColor, bool pCenter, bool pBold = false)
        {
            Text t = UiBridge.TextAt(_content, pText, pSize,
                pCenter ? TextAnchor.MiddleCenter : TextAnchor.MiddleLeft,
                pColor, LeftPad + pX, pY, pW, RowHeight - 4f);
            // 关键：文字默认 raycastTarget=true 会挡住下面的点击区
            if (t != null) t.raycastTarget = false;
        }

        /// <summary>
        /// 给整行加点击热区 + 悬停高亮。
        ///
        /// 关键点：
        ///   1. 热区用空 RectTransform + 透明 Image + Button，位置精确对齐行
        ///   2. Button 的 ColorTint 用 highlightColor 做悬停高亮
        ///   3. 行内所有文字必须 raycastTarget=false，否则会挡住热区
        ///      （UiKit.TextAt 默认是 true，这是之前"点不上"的真正原因）
        /// </summary>
        private static void AddRowClickZone(int pRowIndex, float pY, string pSurname)
        {
            try
            {
                var go = new GameObject("row_click_" + pRowIndex, typeof(RectTransform));
                go.transform.SetParent(_content, false);

                var rt = go.GetComponent<RectTransform>();
                rt.anchorMin = new Vector2(0f, 1f);
                rt.anchorMax = new Vector2(0f, 1f);
                rt.pivot = new Vector2(0f, 1f);
                rt.anchoredPosition = new Vector2(LeftPad, -pY);
                rt.sizeDelta = new Vector2(DesignWidth - LeftPad - RightPad, RowHeight);

                var img = go.AddComponent<Image>();
                // 平时几乎透明，悬停时用 ColorTint 提亮
                img.color = new Color(1f, 1f, 1f, 0.02f);
                img.raycastTarget = true;

                var btn = go.AddComponent<Button>();
                btn.targetGraphic = img;
                btn.transition = Selectable.Transition.ColorTint;

                var colors = btn.colors;
                colors.normalColor = new Color(1f, 1f, 1f, 0.02f);
                colors.highlightedColor = new Color(0.72f, 0.62f, 0.32f, 0.22f);  // 金色悬停
                colors.pressedColor = new Color(0.72f, 0.62f, 0.32f, 0.36f);
                colors.selectedColor = new Color(1f, 1f, 1f, 0.02f);
                colors.disabledColor = new Color(1f, 1f, 1f, 0f);
                colors.colorMultiplier = 1f;
                colors.fadeDuration = 0.08f;
                btn.colors = colors;

                string surname = pSurname;
                btn.onClick.AddListener(delegate { OpenDetail(surname); });

                // 放在最底层，让文字浮在上面（文字已设为不接收点击）
                go.transform.SetAsFirstSibling();
            }
            catch (Exception ex)
            {
                ExtLog.Debug("AddRowClickZone 失败: " + ex.Message);
            }
        }

        /// <summary>打开某个姓氏的详情窗口。</summary>
        private static void OpenDetail(string pSurname)
        {
            try
            {
                if (_content == null)
                {
                    ExtLog.Warn("SurnameWindow: 内容容器已失效，无法打开详情");
                    return;
                }
                SurnameDetailWindow.Open(_content, pSurname);
            }
            catch (Exception e)
            {
                ExtLog.Warn("打开姓氏详情失败: " + e.Message);
            }
        }
    }
}
